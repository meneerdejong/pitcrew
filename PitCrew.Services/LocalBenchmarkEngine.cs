using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Data.Common;

namespace PitCrewSharp.Services;

/// <summary>
/// Local benchmark engine — C# port of benchmark_engine.py.
/// Calculates personal benchmarks from local SQLite data.
/// Fetches community benchmarks from server when available.
/// </summary>
public class LocalBenchmarkEngine
{
    private readonly LocalTelemetryStore _store;
    private PitCrewApiClient? _apiClient;

    private const int MinLapsForBenchmark = 5;
    private const int MinPassesForCorner = 3;

    public LocalBenchmarkEngine(LocalTelemetryStore store, PitCrewApiClient? apiClient = null)
    {
        _store = store;
        _apiClient = apiClient;
    }

    /// <summary>Set or update the API client for community benchmarks.</summary>
    public void SetApiClient(PitCrewApiClient? client) => _apiClient = client;

    /// <summary>
    /// Combined personal + community benchmarks.
    /// </summary>
    public async Task<MergedBenchmark> GetMergedBenchmarkAsync(string track, string car, string gameName)
    {
        var result = new MergedBenchmark();

        // Personal benchmarks (always available offline)
        try { result.Personal = CalculatePersonalBenchmark(track, car, gameName); } catch { }
        try { result.PersonalCorners = CalculatePersonalCornerBenchmarks(track, car, gameName); } catch { }

        // Community benchmarks (server-dependent)
        if (_apiClient != null)
        {
            try
            {
                var communityTask = FetchCommunityBenchmarkAsync(track, car, gameName);
                var cornersTask = FetchCommunityCornerBenchmarksAsync(track, car, gameName);
                var setupTask = FetchCommunitySetupBenchmarkAsync(track, car, gameName);

                await Task.WhenAll(communityTask, cornersTask, setupTask);

                result.Community = communityTask.Result;
                result.CommunityCorners = cornersTask.Result;
                result.CommunitySetup = setupTask.Result;

                // Calculate player percentile if we have both personal best and community data
                if (result.Personal != null && result.Community != null && result.Personal.BestLap > 0)
                {
                    result.Community.PlayerPercentile = CalculatePercentile(
                        result.Personal.BestLap, result.Community);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[Benchmark] Community fetch failed: {ex.Message}");
            }
        }

        return result;
    }

    /// <summary>
    /// Calculate personal benchmark from own historical lap times on same track+car+game.
    /// </summary>
    public PersonalBenchmark? CalculatePersonalBenchmark(string track, string car, string gameName)
    {
        using var conn = _store.CreateReadConnection();
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT lt.lap_time FROM lap_times lt
            JOIN sessions s ON lt.session_id = s.id
            WHERE s.track = @track AND s.car = @car
            AND (@game = '' OR s.game_name = @game)
            AND lt.valid = 1 AND lt.lap_time > 0
            ORDER BY lt.lap_time";
        cmd.Parameters.AddWithValue("@track", track);
        cmd.Parameters.AddWithValue("@car", car);
        cmd.Parameters.AddWithValue("@game", gameName ?? "");

        var times = new List<float>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            times.Add(reader.GetFloat(0));

        if (times.Count < MinLapsForBenchmark) return null;

        // Count sessions
        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = @"
            SELECT COUNT(DISTINCT s.id) FROM sessions s
            JOIN lap_times lt ON lt.session_id = s.id
            WHERE s.track = @track AND s.car = @car
            AND (@game = '' OR s.game_name = @game)
            AND lt.valid = 1 AND lt.lap_time > 0";
        cmd2.Parameters.AddWithValue("@track", track);
        cmd2.Parameters.AddWithValue("@car", car);
        cmd2.Parameters.AddWithValue("@game", gameName ?? "");
        int sessions = Convert.ToInt32(cmd2.ExecuteScalar());

        return new PersonalBenchmark
        {
            BestLap = times[0],
            AvgLap = (float)times.Average(),
            MedianLap = Percentile(times, 0.50f),
            P10Lap = Percentile(times, 0.10f),
            P25Lap = Percentile(times, 0.25f),
            P75Lap = Percentile(times, 0.75f),
            P90Lap = Percentile(times, 0.90f),
            StdDev = StdDev(times),
            TotalSessions = sessions,
            TotalValidLaps = times.Count
        };
    }

    /// <summary>
    /// Calculate personal corner benchmarks from own corner_passes data.
    /// </summary>
    public List<PersonalCornerBenchmark>? CalculatePersonalCornerBenchmarks(string track, string car, string gameName)
    {
        using var conn = _store.CreateReadConnection();
        conn.Open();

        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT cp.corner_number,
                   COUNT(*) as passes,
                   AVG(cp.entry_speed) * 3.6, MIN(cp.entry_speed) * 3.6,
                   AVG(cp.min_speed) * 3.6, MIN(cp.min_speed) * 3.6,
                   AVG(cp.exit_speed) * 3.6, MAX(cp.exit_speed) * 3.6,
                   AVG(cp.brake_point_distance), MIN(cp.brake_point_distance),
                   AVG(cp.trail_braking) * 100
            FROM corner_passes cp
            JOIN sessions s ON cp.session_id = s.id
            WHERE s.track = @track AND s.car = @car
            AND (@game = '' OR s.game_name = @game)
            GROUP BY cp.corner_number
            HAVING COUNT(*) >= @minPasses
            ORDER BY cp.corner_number";
        cmd.Parameters.AddWithValue("@track", track);
        cmd.Parameters.AddWithValue("@car", car);
        cmd.Parameters.AddWithValue("@game", gameName ?? "");
        cmd.Parameters.AddWithValue("@minPasses", MinPassesForCorner);

        var corners = new List<PersonalCornerBenchmark>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            corners.Add(new PersonalCornerBenchmark
            {
                CornerNumber = reader.GetInt32(0),
                TotalPasses = reader.GetInt32(1),
                AvgEntrySpeed = SafeFloat(reader, 2),
                BestEntrySpeed = SafeFloat(reader, 3),
                AvgMinSpeed = SafeFloat(reader, 4),
                BestMinSpeed = SafeFloat(reader, 5),
                AvgExitSpeed = SafeFloat(reader, 6),
                BestExitSpeed = SafeFloat(reader, 7),
                AvgBrakeDistance = SafeFloat(reader, 8),
                BestBrakeDistance = SafeFloat(reader, 9),
                TrailBrakingPct = SafeFloat(reader, 10)
            });
        }

        return corners.Count > 0 ? corners : null;
    }

    /// <summary>
    /// Fetch community track benchmark from server API.
    /// </summary>
    public async Task<CommunityBenchmark?> FetchCommunityBenchmarkAsync(string track, string car, string gameName)
    {
        if (_apiClient == null) return null;
        try
        {
            var data = await _apiClient.GetTrackBenchmarkAsync(track, car, gameName);
            if (data == null) return null;

            var json = data.Value;
            if (!json.TryGetProperty("benchmark", out var b)) return null;

            return new CommunityBenchmark
            {
                BestLap = GetFloat(b, "best_lap"),
                AvgLap = GetFloat(b, "avg_lap"),
                MedianLap = GetFloat(b, "median_lap"),
                P10Lap = GetFloat(b, "p10_lap"),
                P25Lap = GetFloat(b, "p25_lap"),
                P75Lap = GetFloat(b, "p75_lap"),
                P90Lap = GetFloat(b, "p90_lap"),
                UniqueDrivers = GetInt(b, "unique_drivers"),
                TotalValidLaps = GetInt(b, "total_valid_laps")
            };
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Benchmark] Community track fetch error: {ex.Message}");
            return null;
        }
    }

    public async Task<List<CommunityCornerBenchmark>?> FetchCommunityCornerBenchmarksAsync(string track, string car, string gameName)
    {
        if (_apiClient == null) return null;
        try
        {
            var data = await _apiClient.GetCornerBenchmarksAsync(track, car, gameName);
            if (data == null) return null;

            var json = data.Value;
            if (!json.TryGetProperty("corners", out var corners) || corners.ValueKind != JsonValueKind.Array)
                return null;

            var result = new List<CommunityCornerBenchmark>();
            foreach (var c in corners.EnumerateArray())
            {
                result.Add(new CommunityCornerBenchmark
                {
                    CornerNumber = GetInt(c, "corner_number"),
                    P50EntrySpeed = GetFloat(c, "p50_entry_speed"),
                    P90EntrySpeed = GetFloat(c, "p90_entry_speed"),
                    P50MinSpeed = GetFloat(c, "p50_min_speed"),
                    P90MinSpeed = GetFloat(c, "p90_min_speed"),
                    P50ExitSpeed = GetFloat(c, "p50_exit_speed"),
                    P90ExitSpeed = GetFloat(c, "p90_exit_speed"),
                    AvgBrakeDistance = GetFloat(c, "avg_brake_distance"),
                    TrailBrakingPct = GetFloat(c, "trail_braking_pct")
                });
            }
            return result.Count > 0 ? result : null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Benchmark] Community corner fetch error: {ex.Message}");
            return null;
        }
    }

    public async Task<CommunitySetupBenchmark?> FetchCommunitySetupBenchmarkAsync(
        string track, string car, string gameName, string weather = "dry")
    {
        if (_apiClient == null) return null;
        try
        {
            var data = await _apiClient.GetSetupBenchmarkAsync(track, car, gameName, weather);
            if (data == null) return null;

            var json = data.Value;
            if (!json.TryGetProperty("benchmark", out var b)) return null;

            return new CommunitySetupBenchmark
            {
                AvgWingFront = GetNullableFloat(b, "avg_wing_front"),
                AvgWingRear = GetNullableFloat(b, "avg_wing_rear"),
                AvgBrakeBias = GetNullableFloat(b, "avg_brake_bias"),
                AvgTractionControl = GetNullableFloat(b, "avg_traction_control"),
                AvgAntiLock = GetNullableFloat(b, "avg_anti_lock"),
                AvgTyrePressureFL = GetNullableFloat(b, "avg_tyre_pressure_fl"),
                AvgTyrePressureFR = GetNullableFloat(b, "avg_tyre_pressure_fr"),
                AvgTyrePressureRL = GetNullableFloat(b, "avg_tyre_pressure_rl"),
                AvgTyrePressureRR = GetNullableFloat(b, "avg_tyre_pressure_rr"),
                AvgRideHeightFL = GetNullableFloat(b, "avg_ride_height_fl"),
                AvgRideHeightFR = GetNullableFloat(b, "avg_ride_height_fr"),
                AvgRideHeightRL = GetNullableFloat(b, "avg_ride_height_rl"),
                AvgRideHeightRR = GetNullableFloat(b, "avg_ride_height_rr"),
                Top20AvgLap = GetNullableFloat(b, "top20_avg_lap"),
                UniqueDrivers = GetInt(b, "unique_drivers")
            };
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Benchmark] Community setup fetch error: {ex.Message}");
            return null;
        }
    }

    #region Helpers

    private static int? CalculatePercentile(float playerBest, CommunityBenchmark bench)
    {
        if (bench.P10Lap <= 0 || bench.P90Lap <= 0) return null;
        if (playerBest <= bench.P10Lap) return 95;
        if (playerBest >= bench.P90Lap) return 5;

        // Linear interpolation between percentile breakpoints
        var breakpoints = new (float lap, int pct)[]
        {
            (bench.P10Lap, 90), (bench.P25Lap, 75), (bench.MedianLap, 50),
            (bench.P75Lap, 25), (bench.P90Lap, 10)
        };

        for (int i = 0; i < breakpoints.Length - 1; i++)
        {
            if (playerBest >= breakpoints[i].lap && playerBest <= breakpoints[i + 1].lap)
            {
                float range = breakpoints[i + 1].lap - breakpoints[i].lap;
                if (range <= 0) return breakpoints[i].pct;
                float ratio = (playerBest - breakpoints[i].lap) / range;
                return (int)(breakpoints[i].pct - ratio * (breakpoints[i].pct - breakpoints[i + 1].pct));
            }
        }
        return 50;
    }

    private static float Percentile(List<float> sorted, float p)
    {
        int idx = Math.Max(0, Math.Min(sorted.Count - 1, (int)(sorted.Count * p)));
        return sorted[idx];
    }

    private static float StdDev(List<float> values)
    {
        if (values.Count < 2) return 0;
        double avg = values.Average();
        double sum = values.Sum(v => (v - avg) * (v - avg));
        return (float)Math.Sqrt(sum / values.Count);
    }

    private static float SafeFloat(DbDataReader reader, int ord)
    {
        if (reader.IsDBNull(ord)) return 0;
        try { return reader.GetFloat(ord); }
        catch { return (float)reader.GetDouble(ord); }
    }

    private static float GetFloat(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number)
            return v.GetSingle();
        return 0;
    }

    private static float? GetNullableFloat(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number)
            return v.GetSingle();
        return null;
    }

    private static int GetInt(JsonElement el, string prop)
    {
        if (el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.Number)
            return v.GetInt32();
        return 0;
    }

    #endregion
}

#region Benchmark Data Models

public class MergedBenchmark
{
    public PersonalBenchmark? Personal { get; set; }
    public CommunityBenchmark? Community { get; set; }
    public List<PersonalCornerBenchmark>? PersonalCorners { get; set; }
    public List<CommunityCornerBenchmark>? CommunityCorners { get; set; }
    public CommunitySetupBenchmark? CommunitySetup { get; set; }
}

public class PersonalBenchmark
{
    public float BestLap { get; set; }
    public float AvgLap { get; set; }
    public float MedianLap { get; set; }
    public float P10Lap { get; set; }
    public float P25Lap { get; set; }
    public float P75Lap { get; set; }
    public float P90Lap { get; set; }
    public float StdDev { get; set; }
    public int TotalSessions { get; set; }
    public int TotalValidLaps { get; set; }
}

public class PersonalCornerBenchmark
{
    public int CornerNumber { get; set; }
    public int TotalPasses { get; set; }
    public float AvgEntrySpeed { get; set; }
    public float BestEntrySpeed { get; set; }
    public float AvgMinSpeed { get; set; }
    public float BestMinSpeed { get; set; }
    public float AvgExitSpeed { get; set; }
    public float BestExitSpeed { get; set; }
    public float AvgBrakeDistance { get; set; }
    public float BestBrakeDistance { get; set; }
    public float TrailBrakingPct { get; set; }
}

public class CommunityBenchmark
{
    public float BestLap { get; set; }
    public float AvgLap { get; set; }
    public float MedianLap { get; set; }
    public float P10Lap { get; set; }
    public float P25Lap { get; set; }
    public float P75Lap { get; set; }
    public float P90Lap { get; set; }
    public int UniqueDrivers { get; set; }
    public int TotalValidLaps { get; set; }
    public int? PlayerPercentile { get; set; }
}

public class CommunityCornerBenchmark
{
    public int CornerNumber { get; set; }
    public float P50EntrySpeed { get; set; }
    public float P90EntrySpeed { get; set; }
    public float P50MinSpeed { get; set; }
    public float P90MinSpeed { get; set; }
    public float P50ExitSpeed { get; set; }
    public float P90ExitSpeed { get; set; }
    public float AvgBrakeDistance { get; set; }
    public float TrailBrakingPct { get; set; }
}

public class CommunitySetupBenchmark
{
    public float? AvgWingFront { get; set; }
    public float? AvgWingRear { get; set; }
    public float? AvgBrakeBias { get; set; }
    public float? AvgTractionControl { get; set; }
    public float? AvgAntiLock { get; set; }
    public float? AvgTyrePressureFL { get; set; }
    public float? AvgTyrePressureFR { get; set; }
    public float? AvgTyrePressureRL { get; set; }
    public float? AvgTyrePressureRR { get; set; }
    public float? AvgRideHeightFL { get; set; }
    public float? AvgRideHeightFR { get; set; }
    public float? AvgRideHeightRL { get; set; }
    public float? AvgRideHeightRR { get; set; }
    public float? Top20AvgLap { get; set; }
    public int UniqueDrivers { get; set; }
}

#endregion
