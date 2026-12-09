using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;
using PitCrewSharp.Services.Localization;

namespace PitCrewSharp.Services;

/// <summary>
/// Local Safety Rating and XP calculator — C# port of rating_calculator.py.
/// Calculates SR (0-5) and XP per session, stores in local SQLite.
/// When server is available, server ratings are authoritative.
/// </summary>
public class LocalRatingCalculator
{
    private readonly LocalTelemetryStore _store;

    // XP level thresholds
    private static readonly (int threshold, string name)[] XpLevels =
    {
        (0, "Rookie"),
        (500, "Amateur"),
        (1500, "Semi-Pro"),
        (3500, "Pro"),
        (7000, "Elite"),
        (15000, "Legend")
    };

    // Safety Rating classes
    private static readonly (float threshold, string cls)[] SrClasses =
    {
        (4.50f, "S"),
        (3.50f, "A"),
        (2.50f, "B"),
        (1.50f, "C"),
        (0.00f, "D")
    };

    public LocalRatingCalculator(LocalTelemetryStore store)
    {
        _store = store;
    }

    /// <summary>
    /// Calculate Safety Rating for a single session (0.00 - 5.00).
    /// Port of rating_calculator.py calculate_session_safety_rating()
    /// </summary>
    public float CalculateSessionSafetyRating(SessionAnalysis analysis)
    {
        var safety = analysis.SafetyMetrics;
        float offTrackPct = safety?.OffTrackPct ?? 0;
        float crashesPerHour = safety?.CrashesPerHour ?? 0;
        float damageTotal = safety?.DamageTotal ?? 0;
        float overlapPct = analysis.BrakingAnalysis?.BrakeThrottleOverlapPct ?? 0;
        float validPct = safety?.ValidLapsPct ?? 100;
        int offTrackEvents = safety?.OffTrackEvents ?? 0;

        // Component scores (each 0-5) with their weight. What the game does not report is left out and the other weights
        // count for the whole (rating_calculator.py, 21 October 2026): offs and crashes only in AMS2, damage only on the 0..1
        // scale, valid laps only when there were laps. A perfect 5 for the unknown put every AC and LMU driver above every
        // AMS2 driver.
        bool surface = safety?.SurfaceKnown ?? true;
        var parts = new List<(float Score, float Weight)>();
        // Rally: left-foot braking (throttle and brake together) is how those cars are driven, not a fault
        bool rally = analysis.GameName.Contains("Rally", StringComparison.OrdinalIgnoreCase)
                     || analysis.GameName.Contains("Richard Burns", StringComparison.OrdinalIgnoreCase);
        if (!rally) parts.Add((MathF.Max(0, 5.0f - overlapPct * 2.0f), 0.10f));
        if (surface)
        {
            parts.Add((MathF.Max(0, 5.0f - offTrackPct * 0.5f), 0.25f));
            parts.Add((MathF.Max(0, 5.0f - crashesPerHour * 1.0f), 0.25f));
            parts.Add((offTrackEvents == 0 ? 5.0f : 0f, 0.10f));
        }
        if (safety?.DamageComparable ?? true) parts.Add((MathF.Max(0, 5.0f - damageTotal * 50f), 0.15f));
        if (analysis.LapTimes.Count > 0) parts.Add((validPct / 100f * 5.0f, 0.15f));

        if (parts.Count == 0) return 3.0f;   // nothing to judge: the starting rating
        float sr = parts.Sum(p => p.Score * p.Weight) / parts.Sum(p => p.Weight);
        return MathF.Round(Math.Clamp(sr, 0f, 5.0f), 2);
    }

    /// <summary>
    /// Calculate XP earned for a single session.
    /// Port of rating_calculator.py calculate_session_xp()
    /// </summary>
    public (int xp, List<(string reason, int amount)> breakdown) CalculateSessionXp(SessionAnalysis analysis)
    {
        int xp = 0;
        var reasons = new List<(string reason, int amount)>();

        int totalLaps = analysis.LapTimes.Count;
        int validLaps = analysis.ValidLaps.Count;
        float duration = analysis.DurationMinutes;

        // Session completed (>=3 laps)
        if (totalLaps >= 3)
        {
            xp += 100;
            reasons.Add((L.Get("rating.session_completed"), 100));
        }

        // Per valid lap
        int lapXp = validLaps * 10;
        xp += lapXp;
        if (lapXp > 0) reasons.Add((L.Get("rating.valid_laps", validLaps), lapXp));

        // Consistency bonus (standard deviation < 2 s over the comparable laps, >= 5 valid laps), as the server
        if (analysis.LapTimeStd > 0 && analysis.LapTimeStd < 2.0f && validLaps >= 5)
        {
            xp += 25;
            reasons.Add((L.Get("rating.consistency_bonus"), 25));
        }

        // Improvement trend: more than a second faster over the session, as the server (the trend text was compared
        // with another translation key)
        if (analysis.LapTimeTrendSeconds < -1.0f)
        {
            xp += 15;
            reasons.Add((L.Get("rating.improvement_over_session"), 15));
        }

        // Clean session (0 crashes, <2% off-track); where the game reports neither, every lap valid
        int crashes = analysis.SafetyMetrics?.CrashCount ?? 99;
        float offTrack = analysis.SafetyMetrics?.OffTrackPct ?? 99;
        bool clean = analysis.SafetyMetrics?.SurfaceKnown == false
            ? totalLaps > 0 && validLaps == totalLaps
            : crashes == 0 && offTrack < 2.0f;
        if (clean)
        {
            xp += 100;
            reasons.Add((L.Get("rating.clean_session"), 100));
        }

        // Wet session
        if (analysis.FuelAnalysis?.IsWet == true || analysis.RainDensity > 0.1f)
        {
            xp += 50;
            reasons.Add((L.Get("rating.wet_session"), 50));
        }

        // Long session (>30 min)
        if (duration > 30)
        {
            xp += 25;
            reasons.Add((L.Get("rating.long_session"), 25));
        }

        // New track / new car / personal best — check against stored personal_bests
        var current = GetCurrentRatings();
        var pbData = current?.PersonalBestsJson != null
            ? JsonSerializer.Deserialize<PersonalBestsData>(current.PersonalBestsJson)
            : new PersonalBestsData();

        if (!string.IsNullOrEmpty(analysis.Track) && !(pbData?.Tracks?.Contains(analysis.Track) == true))
        {
            xp += 75;
            reasons.Add((L.Get("rating.new_track"), 75));
        }

        if (!string.IsNullOrEmpty(analysis.Car) && !(pbData?.Cars?.Contains(analysis.Car) == true))
        {
            xp += 50;
            reasons.Add((L.Get("rating.new_car"), 50));
        }

        // Personal best
        if (analysis.BestLapTime > 0 && !string.IsNullOrEmpty(analysis.Track))
        {
            float? trackPb = pbData?.TrackBests?.GetValueOrDefault(analysis.Track);
            if (trackPb == null || analysis.BestLapTime < trackPb)
            {
                xp += 50;
                reasons.Add((L.Get("rating.personal_best"), 50));
            }
        }

        return (xp, reasons);
    }

    /// <summary>
    /// Update running ratings in local_driver_ratings table.
    /// Port of rating_calculator.py update_driver_ratings()
    /// </summary>
    public LocalDriverRatings UpdateDriverRatings(long sessionId, SessionAnalysis analysis, float sessionSr, int sessionXp)
    {
        var existing = GetCurrentRatings() ?? new LocalDriverRatings();

        // Safety Rating: weighted moving average
        float newSr;
        if (existing.SessionsCompleted == 0)
            newSr = sessionSr;
        else
            newSr = MathF.Round(existing.SafetyRating * 0.7f + sessionSr * 0.3f, 2);
        newSr = Math.Clamp(newSr, 0f, 5.0f);

        int newXp = existing.TotalXp + sessionXp;
        int newSessions = existing.SessionsCompleted + 1;
        int newLaps = existing.TotalLaps + analysis.ValidLaps.Count;
        float newDriveHours = existing.TotalDriveTimeHours + analysis.DurationMinutes / 60f;

        // Update personal bests
        var pbData = existing.PersonalBestsJson != null
            ? JsonSerializer.Deserialize<PersonalBestsData>(existing.PersonalBestsJson)
            : new PersonalBestsData();

        pbData!.Tracks ??= new List<string>();
        pbData.Cars ??= new List<string>();
        pbData.TrackBests ??= new Dictionary<string, float>();

        if (!string.IsNullOrEmpty(analysis.Track) && !pbData.Tracks.Contains(analysis.Track))
            pbData.Tracks.Add(analysis.Track);
        if (!string.IsNullOrEmpty(analysis.Car) && !pbData.Cars.Contains(analysis.Car))
            pbData.Cars.Add(analysis.Car);
        if (analysis.BestLapTime > 0 && !string.IsNullOrEmpty(analysis.Track))
        {
            if (!pbData.TrackBests.ContainsKey(analysis.Track) || analysis.BestLapTime < pbData.TrackBests[analysis.Track])
                pbData.TrackBests[analysis.Track] = analysis.BestLapTime;
        }

        string srClass = GetSrClass(newSr);
        string xpLevel = GetXpLevel(newXp);

        var updated = new LocalDriverRatings
        {
            SafetyRating = newSr,
            SafetyClass = srClass,
            TotalXp = newXp,
            XpLevel = xpLevel,
            SessionsCompleted = newSessions,
            TotalLaps = newLaps,
            TotalDriveTimeHours = MathF.Round(newDriveHours, 2),
            TracksDriven = pbData.Tracks.Count,
            CarsDriven = pbData.Cars.Count,
            PersonalBestsJson = JsonSerializer.Serialize(pbData)
        };

        SaveLocalDriverRatings(updated);
        SaveLocalRatingHistory(sessionId, sessionSr, sessionXp, newSr, newXp, xpLevel, srClass);

        return updated;
    }

    public LocalDriverRatings? GetCurrentRatings()
    {
        try
        {
            using var conn = _store.CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT safety_rating, safety_class, total_xp, xp_level, " +
                "sessions_completed, total_laps, total_drive_time_hours, " +
                "tracks_driven, cars_driven, personal_bests_json FROM local_driver_ratings LIMIT 1";

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
            {
                return new LocalDriverRatings
                {
                    SafetyRating = reader.GetFloat(0),
                    SafetyClass = reader.GetString(1),
                    TotalXp = reader.GetInt32(2),
                    XpLevel = reader.GetString(3),
                    SessionsCompleted = reader.GetInt32(4),
                    TotalLaps = reader.GetInt32(5),
                    TotalDriveTimeHours = reader.GetFloat(6),
                    TracksDriven = reader.GetInt32(7),
                    CarsDriven = reader.GetInt32(8),
                    PersonalBestsJson = reader.IsDBNull(9) ? null : reader.GetString(9)
                };
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RatingCalc] Error reading ratings: {ex.Message}");
        }
        return null;
    }

    public List<LocalRatingHistoryEntry> GetRatingHistory()
    {
        var history = new List<LocalRatingHistoryEntry>();
        try
        {
            using var conn = _store.CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT session_id, safety_rating, safety_class, session_sr, " +
                "xp_earned, total_xp, xp_level, created_at " +
                "FROM local_rating_history ORDER BY id";

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                history.Add(new LocalRatingHistoryEntry
                {
                    SessionId = reader.GetInt64(0),
                    SafetyRating = reader.GetFloat(1),
                    SafetyClass = reader.GetString(2),
                    SessionSr = reader.GetFloat(3),
                    XpEarned = reader.GetInt32(4),
                    TotalXp = reader.GetInt32(5),
                    XpLevel = reader.GetString(6),
                    CreatedAt = reader.IsDBNull(7) ? "" : reader.GetString(7)
                });
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RatingCalc] Error reading history: {ex.Message}");
        }
        return history;
    }

    private void SaveLocalDriverRatings(LocalDriverRatings ratings)
    {
        try
        {
            using var conn = LocalTelemetryDatabase.CreateConnection(GetDbPath(), readOnly: false);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR REPLACE INTO local_driver_ratings
                (id, safety_rating, safety_class, total_xp, xp_level,
                 sessions_completed, total_laps, total_drive_time_hours,
                 tracks_driven, cars_driven, personal_bests_json, updated_at)
                VALUES (1, @sr, @cls, @xp, @lvl, @sess, @laps, @hrs, @tracks, @cars, @pb, datetime('now'))";
            cmd.Parameters.AddWithValue("@sr", ratings.SafetyRating);
            cmd.Parameters.AddWithValue("@cls", ratings.SafetyClass);
            cmd.Parameters.AddWithValue("@xp", ratings.TotalXp);
            cmd.Parameters.AddWithValue("@lvl", ratings.XpLevel);
            cmd.Parameters.AddWithValue("@sess", ratings.SessionsCompleted);
            cmd.Parameters.AddWithValue("@laps", ratings.TotalLaps);
            cmd.Parameters.AddWithValue("@hrs", ratings.TotalDriveTimeHours);
            cmd.Parameters.AddWithValue("@tracks", ratings.TracksDriven);
            cmd.Parameters.AddWithValue("@cars", ratings.CarsDriven);
            cmd.Parameters.AddWithValue("@pb", (object?)ratings.PersonalBestsJson ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RatingCalc] Error saving ratings: {ex.Message}");
        }
    }

    private void SaveLocalRatingHistory(long sessionId, float sessionSr, int xpEarned,
        float totalSr, int totalXp, string xpLevel, string srClass)
    {
        try
        {
            using var conn = LocalTelemetryDatabase.CreateConnection(GetDbPath(), readOnly: false);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO local_rating_history
                (session_id, safety_rating, safety_class, session_sr, xp_earned, total_xp, xp_level, created_at)
                VALUES (@sid, @sr, @cls, @ssr, @xpe, @xp, @lvl, datetime('now'))";
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@sr", totalSr);
            cmd.Parameters.AddWithValue("@cls", srClass);
            cmd.Parameters.AddWithValue("@ssr", sessionSr);
            cmd.Parameters.AddWithValue("@xpe", xpEarned);
            cmd.Parameters.AddWithValue("@xp", totalXp);
            cmd.Parameters.AddWithValue("@lvl", xpLevel);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[RatingCalc] Error saving history: {ex.Message}");
        }
    }

    private string GetDbPath() => _store.GetDatabasePath();

    public static string GetSrClass(float sr)
    {
        foreach (var (threshold, cls) in SrClasses)
            if (sr >= threshold) return cls;
        return "D";
    }

    public static string GetXpLevel(int xp)
    {
        string level = "Rookie";
        foreach (var (threshold, name) in XpLevels)
            if (xp >= threshold) level = name;
        return level;
    }
}

#region Rating Data Models

public class LocalDriverRatings
{
    public float SafetyRating { get; set; } = 3.0f;
    public string SafetyClass { get; set; } = "B";
    public int TotalXp { get; set; }
    public string XpLevel { get; set; } = "Rookie";
    public int SessionsCompleted { get; set; }
    public int TotalLaps { get; set; }
    public float TotalDriveTimeHours { get; set; }
    public int TracksDriven { get; set; }
    public int CarsDriven { get; set; }
    public string? PersonalBestsJson { get; set; }
}

public class LocalRatingHistoryEntry
{
    public long SessionId { get; set; }
    public float SafetyRating { get; set; }
    public string SafetyClass { get; set; } = "";
    public float SessionSr { get; set; }
    public int XpEarned { get; set; }
    public int TotalXp { get; set; }
    public string XpLevel { get; set; } = "";
    public string CreatedAt { get; set; } = "";
}

public class PersonalBestsData
{
    public List<string>? Tracks { get; set; } = new();
    public List<string>? Cars { get; set; } = new();
    public Dictionary<string, float>? TrackBests { get; set; } = new();
}

#endregion
