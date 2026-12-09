using System.Data.SQLite;
using System.Text.Json;
using PitCrewSharp.Services.Ai;

namespace PitCrewSharp.Services;

/// <summary>
/// What the coaches remember between sessions (Docs/research/driving-coaching.md §10.6, spaced review): the corner Jack
/// worked on last with this car on this track, and the best laps of earlier practice sessions for Carlo's plateau check.
/// </summary>
public partial class LocalTelemetryStore
{
    private void EnsurePracticeTables()
    {
        const string schema = @"
            CREATE TABLE IF NOT EXISTS coach_focus (
                game TEXT NOT NULL,
                track TEXT NOT NULL,
                variation TEXT NOT NULL,
                car TEXT NOT NULL,
                session_id INTEGER,
                turn_number INTEGER NOT NULL,
                finding TEXT NOT NULL,
                rung INTEGER NOT NULL,
                saved_at TEXT NOT NULL,
                PRIMARY KEY (game, track, variation, car)
            );
            CREATE TABLE IF NOT EXISTS coach_focus_plan (
                game TEXT NOT NULL,
                track TEXT NOT NULL,
                variation TEXT NOT NULL,
                car TEXT NOT NULL,
                session_id INTEGER NOT NULL,
                points TEXT NOT NULL,
                saved_at TEXT NOT NULL,
                PRIMARY KEY (game, track, variation, car)
            );";
        AddMissingColumns(schema);
        using var cmd = new SQLiteCommand(schema, _connection);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// Only from the UI thread: the plan an AI debrief made for the next session (FocusPoint, Docs/PLAN-AI-COACHING.md part 4).
    /// The whole plan is kept for the next debrief (GetCoachFocusPlan), and its first point becomes Jack's focus corner for
    /// the next session with this car here (coach_focus). Not when the debriefed session is no longer the latest with this
    /// car here, or Jack's own focus is from a later session: an old report opened again must not undo newer work.
    /// </summary>
    /// <returns>Null when saved, otherwise why not (for the log).</returns>
    public string? SaveCoachFocusPlan(IReadOnlyList<FocusPoint> points)
    {
        if (_connection == null) return "no database";
        if (points.Count == 0) return "no points";
        int sessionId = points[0].SessionId;
        try
        {
            string game, track, variation, car;
            using (var cmd = new SQLiteCommand(@"SELECT IFNULL(game_name, ''), track, IFNULL(track_variation, ''), car
                                                 FROM sessions WHERE id = @s", _connection))
            {
                cmd.Parameters.AddWithValue("@s", sessionId);
                using var r = cmd.ExecuteReader();
                if (!r.Read()) return $"session {sessionId} not found";
                (game, track, variation, car) = (r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3));
            }
            using (var cmd = new SQLiteCommand(@"SELECT COUNT(*) FROM sessions s
                    WHERE s.id > @s AND IFNULL(s.game_name, '') = @g AND s.track = @t AND IFNULL(s.track_variation, '') = @v AND s.car = @c
                      AND EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)", _connection))
            {
                cmd.Parameters.AddWithValue("@s", sessionId);
                cmd.Parameters.AddWithValue("@g", game);
                cmd.Parameters.AddWithValue("@t", track);
                cmd.Parameters.AddWithValue("@v", variation);
                cmd.Parameters.AddWithValue("@c", car);
                if (Convert.ToInt64(cmd.ExecuteScalar()) > 0) return "a later session with this car here was driven since";
            }
            using (var cmd = new SQLiteCommand(@"SELECT session_id FROM coach_focus
                    WHERE game = @g AND track = @t AND variation = @v AND car = @c", _connection))
            {
                cmd.Parameters.AddWithValue("@g", game);
                cmd.Parameters.AddWithValue("@t", track);
                cmd.Parameters.AddWithValue("@v", variation);
                cmd.Parameters.AddWithValue("@c", car);
                if (cmd.ExecuteScalar() is long focusSession && focusSession > sessionId) return "Jack's focus is from a later session";
            }

            var json = JsonSerializer.Serialize(points.Select(p => new { corner = p.Corner, aspect = p.Aspect, why = p.Why }));
            using (var cmd = new SQLiteCommand(@"INSERT OR REPLACE INTO coach_focus_plan (game, track, variation, car, session_id, points, saved_at)
                                                 VALUES (@g, @t, @v, @c, @s, @p, @u)", _connection))
            {
                cmd.Parameters.AddWithValue("@g", game);
                cmd.Parameters.AddWithValue("@t", track);
                cmd.Parameters.AddWithValue("@v", variation);
                cmd.Parameters.AddWithValue("@c", car);
                cmd.Parameters.AddWithValue("@s", sessionId);
                cmd.Parameters.AddWithValue("@p", json);
                cmd.Parameters.AddWithValue("@u", DateTime.UtcNow.ToString("o"));
                cmd.ExecuteNonQuery();
            }
            SaveCoachFocus(game, track, variation, car, sessionId, points[0].Corner, points[0].Finding.ToString(), (int)points[0].Rung);
            return null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] SaveCoachFocusPlan: {ex.Message}");
            return ex.Message;
        }
    }

    /// <summary>The plan of the last AI debrief with this car here, from a session before <paramref name="beforeSessionId"/>; null if none.</summary>
    public CoachFocusPlan? GetCoachFocusPlan(string game, string track, string variation, string car, int beforeSessionId)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT session_id, points, saved_at FROM coach_focus_plan
                WHERE game = $g AND track = $t AND variation = $v AND car = $c AND session_id < $b";
            cmd.Parameters.AddWithValue("$g", game ?? "");
            cmd.Parameters.AddWithValue("$t", track ?? "");
            cmd.Parameters.AddWithValue("$v", variation ?? "");
            cmd.Parameters.AddWithValue("$c", car ?? "");
            cmd.Parameters.AddWithValue("$b", beforeSessionId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            int sessionId = r.GetInt32(0);
            using var doc = JsonDocument.Parse(r.GetString(1));
            var points = doc.RootElement.EnumerateArray()
                .Select(p => new FocusPoint(sessionId, p.GetProperty("corner").GetInt32(), p.GetProperty("aspect").GetString() ?? "",
                    p.TryGetProperty("why", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null))
                .Where(p => FocusPoint.Aspects.ContainsKey(p.Aspect))
                .ToList();
            var saved = DateTime.Parse(r.GetString(2), System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind);
            return points.Count > 0 ? new CoachFocusPlan(sessionId, saved.ToUniversalTime(), points) : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetCoachFocusPlan: {ex.Message}");
            return null;
        }
    }

    /// <summary>Only from the UI thread: the corner Jack works on now, replacing what was there for this car and track.</summary>
    public void SaveCoachFocus(string game, string track, string variation, string car, int sessionId,
        int turnNumber, string finding, int rung)
    {
        if (_connection == null) return;
        try
        {
            using var cmd = new SQLiteCommand(@"
                INSERT OR REPLACE INTO coach_focus (game, track, variation, car, session_id, turn_number, finding, rung, saved_at)
                VALUES (@g, @t, @v, @c, @s, @n, @f, @r, @u)", _connection);
            cmd.Parameters.AddWithValue("@g", game ?? "");
            cmd.Parameters.AddWithValue("@t", track ?? "");
            cmd.Parameters.AddWithValue("@v", variation ?? "");
            cmd.Parameters.AddWithValue("@c", car ?? "");
            cmd.Parameters.AddWithValue("@s", sessionId > 0 ? sessionId : DBNull.Value);
            cmd.Parameters.AddWithValue("@n", turnNumber);
            cmd.Parameters.AddWithValue("@f", finding ?? "");
            cmd.Parameters.AddWithValue("@r", rung);
            cmd.Parameters.AddWithValue("@u", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] SaveCoachFocus: {ex.Message}");
        }
    }

    /// <summary>The corner Jack worked on last time with this car on this track, from an earlier session; null if none.</summary>
    public int? GetCoachFocusTurn(string game, string track, string variation, string car, int excludeSessionId)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT turn_number FROM coach_focus
                WHERE game = $g AND track = $t AND variation = $v AND car = $c AND IFNULL(session_id, -1) != $x";
            cmd.Parameters.AddWithValue("$g", game ?? "");
            cmd.Parameters.AddWithValue("$t", track ?? "");
            cmd.Parameters.AddWithValue("$v", variation ?? "");
            cmd.Parameters.AddWithValue("$c", car ?? "");
            cmd.Parameters.AddWithValue("$x", excludeSessionId);
            return cmd.ExecuteScalar() is long n ? (int)n : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetCoachFocusTurn: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The best valid lap of each earlier practice-like session (practice, qualifying, time attack) with this car on this
    /// track, newest first; only sessions with at least three valid laps.
    /// </summary>
    /// <param name="wet">Only sessions with rain (true) or without (false); null: any (a wet best is no plateau for dry).</param>
    public List<float> GetRecentPracticeBests(string game, string track, string variation, string car,
        int excludeSessionId, int limit, bool? wet = null)
    {
        var bests = new List<float>();
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT MIN(l.lap_time) FROM sessions s JOIN lap_times l ON l.session_id = s.id
                WHERE s.track = $t AND IFNULL(s.track_variation, '') = $v AND IFNULL(s.game_name, '') = $g AND s.car = $c
                  AND s.id != $x AND s.session_type IN ('Practice', 'Qualify', 'TimeAttack', 'Test')
                  AND l.valid = 1 AND l.lap_time > 0
                  AND ($w IS NULL OR $w = EXISTS (SELECT 1 FROM telemetry tw WHERE tw.session_id = s.id AND tw.rain_density > 0.05))
                GROUP BY s.id HAVING COUNT(*) >= 3
                ORDER BY s.id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$w", wet is bool w ? (w ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("$t", track ?? "");
            cmd.Parameters.AddWithValue("$v", variation ?? "");
            cmd.Parameters.AddWithValue("$g", game ?? "");
            cmd.Parameters.AddWithValue("$c", car ?? "");
            cmd.Parameters.AddWithValue("$x", excludeSessionId);
            cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read()) bests.Add((float)r.GetDouble(0));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetRecentPracticeBests: {ex.Message}");
        }
        return bests;
    }

    /// <summary>The local id of a session the server knows by <paramref name="serverId"/>; null if it was not driven here.</summary>
    public int? LocalSessionIdForServer(int serverId)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id FROM sessions WHERE server_id = $s ORDER BY id DESC LIMIT 1";
            cmd.Parameters.AddWithValue("$s", serverId);
            return cmd.ExecuteScalar() is long id ? (int)id : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] LocalSessionIdForServer: {ex.Message}");
            return null;
        }
    }

    /// <summary>The car and its class of a local session, or null.</summary>
    public (string Car, string CarClass)? GetSessionCar(int sessionId)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT IFNULL(car, ''), IFNULL(car_class, '') FROM sessions WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", sessionId);
            using var r = cmd.ExecuteReader();
            return r.Read() ? (r.GetString(0), r.GetString(1)) : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetSessionCar: {ex.Message}");
            return null;
        }
    }

    /// <summary>Game, track, layout and length of a local session (for its corner map), or null.</summary>
    public (string Game, string Track, string Variation, float Length)? GetSessionTrackInfo(int sessionId)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT IFNULL(game_name, ''), IFNULL(track, ''), IFNULL(track_variation, ''), IFNULL(track_length, 0)
                FROM sessions WHERE id = $id";
            cmd.Parameters.AddWithValue("$id", sessionId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return (r.GetString(0), r.GetString(1), r.GetString(2), (float)r.GetDouble(3));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetSessionTrackInfo: {ex.Message}");
            return null;
        }
    }
}
