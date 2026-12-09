using System.Data.SQLite;
using System.Data.Common;
using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>
/// The coaches' memory of earlier sessions (SessionMemory): read from what every session keeps anyway (lap times, the
/// telemetry's surface and crash state), so the sessions driven before the memory existed count too; plus the note the coaches
/// leave at the end of a session (coach_notes) for what the telemetry does not hold: the place in the class, Carlo's last setup
/// step.
/// </summary>
public partial class LocalTelemetryStore
{
    /// <summary>Earlier sessions the coaches look back on (on this track and layout, any car).</summary>
    public const int MemorySessions = 8;

    private void EnsureMemoryTables()
    {
        const string schema = @"
            CREATE TABLE IF NOT EXISTS coach_notes (
                session_id INTEGER PRIMARY KEY,
                finish_rank INTEGER,
                grid_rank INTEGER,
                field_size INTEGER,
                class_name TEXT,
                setup_step TEXT,
                saved_at TEXT NOT NULL
            );";
        AddMissingColumns(schema);
        using var cmd = new SQLiteCommand(schema, _connection);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Only from the UI thread: what the coaches noted at the end of a session.</summary>
    public void SaveCoachNote(int sessionId, int? finishRank, int? gridRank, int? fieldSize, string? className, string? setupStep)
    {
        if (_connection == null || sessionId <= 0) return;
        if (finishRank is null && setupStep is null) return;
        try
        {
            using var cmd = new SQLiteCommand(@"
                INSERT OR REPLACE INTO coach_notes (session_id, finish_rank, grid_rank, field_size, class_name, setup_step, saved_at)
                VALUES (@s, @f, @g, @n, @c, @u, @t)", _connection);
            cmd.Parameters.AddWithValue("@s", sessionId);
            cmd.Parameters.AddWithValue("@f", finishRank is int f ? f : DBNull.Value);
            cmd.Parameters.AddWithValue("@g", gridRank is int g ? g : DBNull.Value);
            cmd.Parameters.AddWithValue("@n", fieldSize is int n ? n : DBNull.Value);
            cmd.Parameters.AddWithValue("@c", string.IsNullOrEmpty(className) ? DBNull.Value : className);
            cmd.Parameters.AddWithValue("@u", string.IsNullOrEmpty(setupStep) ? DBNull.Value : setupStep);
            cmd.Parameters.AddWithValue("@t", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] SaveCoachNote: {ex.Message}");
        }
    }

    /// <summary>The earlier sessions on this track and layout, newest first (background thread).</summary>
    public List<SessionMemory> GetSessionMemories(string game, string track, string variation, int beforeSessionId,
        int limit = MemorySessions)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            return ReadSessionMemories(conn, game, track, variation, beforeSessionId, limit);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetSessionMemories: {ex.Message}");
            return new List<SessionMemory>();
        }
    }

    /// <summary>
    /// The sessions before <paramref name="beforeSessionId"/> (0: all) on this track and layout with at least one timed lap,
    /// newest first. Also for the replay tools, on their own read-only connection.
    /// </summary>
    public static List<SessionMemory> ReadSessionMemories(DbConnection conn, string game, string track, string variation,
        int beforeSessionId, int limit = MemorySessions)
    {
        var rows = new List<(int Id, string Car, string Type, string Started, bool Wet)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
                SELECT s.id, IFNULL(s.car, ''), IFNULL(s.session_type, ''), IFNULL(s.started_at, ''),
                       IFNULL(s.weather_avg_rain, IFNULL(s.weather_rain_density, 0)) > 0.1
                FROM sessions s
                WHERE s.track = $t AND IFNULL(s.track_variation, '') = $v AND IFNULL(s.game_name, '') = $g
                  AND ($b <= 0 OR s.id < $b)
                  AND EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)
                ORDER BY s.id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$t", track ?? "");
            cmd.Parameters.AddWithValue("$v", variation ?? "");
            cmd.Parameters.AddWithValue("$g", game ?? "");
            cmd.Parameters.AddWithValue("$b", beforeSessionId);
            cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                rows.Add((r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetString(3), r.GetInt64(4) != 0));
        }

        bool surface = (game ?? "").Contains("Automobilista", StringComparison.OrdinalIgnoreCase);
        bool hasNotes = TableExists(conn, "coach_notes");
        var list = new List<SessionMemory>();
        foreach (var (id, car, type, started, wet) in rows)
        {
            int laps = 0;
            float best = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"SELECT COUNT(*), MIN(CASE WHEN valid = 1 THEN lap_time END) FROM lap_times
                                    WHERE session_id = $s AND lap_time > 0";
                cmd.Parameters.AddWithValue("$s", id);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    laps = r.GetInt32(0);
                    best = r.IsDBNull(1) ? 0f : (float)r.GetDouble(1);
                }
            }

            var offs = new List<float>();
            int spins = 0;
            if (surface)
            {
                long last = long.MinValue;
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = $"SELECT id, lap_distance FROM telemetry WHERE session_id = $s AND speed > 10 AND "
                                      + PostSessionAnalyzer.OffFrameSql() + " ORDER BY id";
                    cmd.Parameters.AddWithValue("$s", id);
                    using var r = cmd.ExecuteReader();
                    while (r.Read())
                    {
                        long rowId = r.GetInt64(0);
                        if (last == long.MinValue || rowId - last > 20) offs.Add(r.IsDBNull(1) ? 0f : (float)r.GetDouble(1));
                        last = rowId;
                    }
                }
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT id FROM telemetry WHERE session_id = $s AND crash_state = 3 ORDER BY id";
                    cmd.Parameters.AddWithValue("$s", id);
                    var ids = new List<long>();
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) ids.Add(r.GetInt64(0));
                    spins = PostSessionAnalyzer.CountEvents(ids, 40);
                }
            }

            int? finish = null, grid = null, field = null;
            string? cls = null, setup = null;
            if (hasNotes)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT finish_rank, grid_rank, field_size, class_name, setup_step FROM coach_notes WHERE session_id = $s";
                cmd.Parameters.AddWithValue("$s", id);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    finish = r.IsDBNull(0) ? null : r.GetInt32(0);
                    grid = r.IsDBNull(1) ? null : r.GetInt32(1);
                    field = r.IsDBNull(2) ? null : r.GetInt32(2);
                    cls = r.IsDBNull(3) ? null : r.GetString(3);
                    setup = r.IsDBNull(4) ? null : r.GetString(4);
                }
            }

            list.Add(new SessionMemory
            {
                SessionId = id,
                StartedUtc = DateTime.TryParse(started, null, System.Globalization.DateTimeStyles.AdjustToUniversal
                                               | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : DateTime.MinValue,
                Car = car,
                SessionType = type,
                Wet = wet,
                Laps = laps,
                BestLap = best,
                OffDistances = offs,
                Spins = spins,
                FinishRank = finish,
                GridRank = grid,
                FieldSize = field,
                ClassName = cls,
                SetupStep = setup,
            });
        }
        return list;
    }

    /// <summary>
    /// The sessions on the same circuit and layout in the other games (CircuitIdentity), newest first, with their laps and best
    /// lap; no offs or notes (their corners are another game's). Background thread.
    /// </summary>
    public List<SessionMemory> GetOtherGameMemories(string game, string track, string variation, float trackLength,
        int beforeSessionId, int limit = MemorySessions)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            return ReadOtherGameMemories(conn, game, track, variation, trackLength, beforeSessionId, limit);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetOtherGameMemories: {ex.Message}");
            return new List<SessionMemory>();
        }
    }

    /// <summary>Also for the replay tools, on their own read-only connection.</summary>
    public static List<SessionMemory> ReadOtherGameMemories(DbConnection conn, string game, string track, string variation,
        float trackLength, int beforeSessionId, int limit = MemorySessions)
    {
        var list = new List<SessionMemory>();
        if (CircuitIdentity.Key(track, variation) == null || trackLength < 500f) return list;
        using var cmd = conn.CreateCommand();
        // The length first (cheap, in SQL), then the name through the track guides' index
        cmd.CommandText = @"
            SELECT s.id, IFNULL(s.game_name, ''), IFNULL(s.track, ''), IFNULL(s.track_variation, ''), IFNULL(s.track_length, 0),
                   IFNULL(s.car, ''), IFNULL(s.session_type, ''), IFNULL(s.started_at, ''),
                   IFNULL(s.weather_avg_rain, IFNULL(s.weather_rain_density, 0)) > 0.1,
                   (SELECT COUNT(*) FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0),
                   (SELECT MIN(l.lap_time) FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0 AND l.valid = 1)
            FROM sessions s
            WHERE IFNULL(s.game_name, '') <> $g AND ($b <= 0 OR s.id < $b)
              AND s.track_length BETWEEN $lo AND $hi
            ORDER BY s.id DESC LIMIT 500";
        cmd.Parameters.AddWithValue("$g", game ?? "");
        cmd.Parameters.AddWithValue("$b", beforeSessionId);
        cmd.Parameters.AddWithValue("$lo", trackLength * (1 - CircuitIdentity.LengthTolerance));
        cmd.Parameters.AddWithValue("$hi", trackLength * (1 + CircuitIdentity.LengthTolerance));
        using var r = cmd.ExecuteReader();
        while (r.Read() && list.Count < limit)
        {
            int laps = r.GetInt32(9);
            if (laps == 0) continue;
            if (!CircuitIdentity.SameCircuit(track, variation, trackLength, r.GetString(2), r.GetString(3), (float)r.GetDouble(4)))
                continue;
            list.Add(new SessionMemory
            {
                SessionId = r.GetInt32(0),
                Game = r.GetString(1),
                StartedUtc = DateTime.TryParse(r.GetString(7), null, System.Globalization.DateTimeStyles.AdjustToUniversal
                                               | System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : DateTime.MinValue,
                Car = r.GetString(5),
                SessionType = r.GetString(6),
                Wet = r.GetInt64(8) != 0,
                Laps = laps,
                BestLap = r.IsDBNull(10) ? 0f : (float)r.GetDouble(10),
            });
        }
        return list;
    }

    private static bool TableExists(DbConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $n";
        cmd.Parameters.AddWithValue("$n", table);
        return cmd.ExecuteScalar() != null;
    }
}
