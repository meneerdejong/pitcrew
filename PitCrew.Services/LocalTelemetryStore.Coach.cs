using System.Data.SQLite;
using PitCrewSharp.Core.Coaching;

namespace PitCrewSharp.Services;

/// <summary>
/// Opslag voor Jacks bochtcoach: de bochtkaart per baan, en de telemetrie van
/// eerdere sessies om daar je beste doorkomst per bocht uit te halen.
///
/// De kaart staat los van de oude track_layouts-tabel: die nummerde bochten
/// op de volgorde waarin je remde en is voor de coach niet meer bruikbaar.
/// </summary>
public partial class LocalTelemetryStore
{
    private void EnsureCoachTables()
    {
        const string schema = @"
            CREATE TABLE IF NOT EXISTS coach_track_maps (
                game TEXT NOT NULL,
                track TEXT NOT NULL,
                variation TEXT NOT NULL,
                map_json TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (game, track, variation)
            );";
        AddMissingColumns(schema);
        using var cmd = new SQLiteCommand(schema, _connection);
        cmd.ExecuteNonQuery();
    }

    public TrackCornerMap? LoadCoachTrackMap(string game, string track, string variation)
    {
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT map_json FROM coach_track_maps WHERE game = $g AND track = $t AND variation = $v";
            cmd.Parameters.AddWithValue("$g", game ?? "");
            cmd.Parameters.AddWithValue("$t", track ?? "");
            cmd.Parameters.AddWithValue("$v", variation ?? "");
            var json = cmd.ExecuteScalar() as string;
            var map = json == null ? null : TrackCornerMap.FromJson(json);
            map?.ApplyOfficialNumbers(track, variation); // the circuit's own corner numbers, as Jack says them
            return map;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] LoadCoachTrackMap: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// A corner map of the same circuit under another layout name with the same length (AMS2's Monza_2020 and Monza_2005
    /// are one layout), or null. With the circuit's own corner numbers, as LoadCoachTrackMap.
    /// </summary>
    public TrackCornerMap? LoadCoachTrackMapSameLength(string game, string track, string variation, float length)
    {
        if (length < 500) return null;
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT map_json FROM coach_track_maps WHERE game = $g AND track = $t";
            cmd.Parameters.AddWithValue("$g", game ?? "");
            cmd.Parameters.AddWithValue("$t", track ?? "");
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0) || TrackCornerMap.FromJson(reader.GetString(0)) is not { } map) continue;
                if (MathF.Abs(map.TrackLength - length) > length * 0.01f) continue;
                map.ApplyOfficialNumbers(track, variation);
                return map;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] LoadCoachTrackMapSameLength: {ex.Message}");
        }
        return null;
    }

    /// <summary>Alleen vanaf de UI-draad: schrijft via de gewone verbinding.</summary>
    public void SaveCoachTrackMap(string game, string track, string variation, TrackCornerMap map)
    {
        if (_connection == null) return;
        try
        {
            using var cmd = new SQLiteCommand(@"
                INSERT OR REPLACE INTO coach_track_maps (game, track, variation, map_json, updated_at)
                VALUES (@g, @t, @v, @j, @u)", _connection);
            cmd.Parameters.AddWithValue("@g", game ?? "");
            cmd.Parameters.AddWithValue("@t", track ?? "");
            cmd.Parameters.AddWithValue("@v", variation ?? "");
            cmd.Parameters.AddWithValue("@j", map.ToJson());
            cmd.Parameters.AddWithValue("@u", DateTime.UtcNow.ToString("o"));
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] SaveCoachTrackMap: {ex.Message}");
        }
    }

    /// <summary>
    /// Eerdere sessies op deze baan, nieuwste eerst. Met <paramref name="car"/>
    /// alleen die auto (voor de beste doorkomsten), zonder elke auto (om een
    /// kaart te bouwen: de bochten liggen voor elke auto op dezelfde plek).
    /// </summary>
    /// <param name="wet">Only sessions with rain (true) or without (false); null: any. A wet lap is no reference for a dry
    /// one or the other way round (9 Oct 2026, Hockenheim in the rain: "you're five km/h over your best" against dry runs).</param>
    public List<int> GetCoachHistorySessions(string game, string track, string variation, string? car,
        int excludeSessionId, int limit, bool? wet = null)
    {
        var ids = new List<int>();
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT s.id FROM sessions s
                WHERE s.track = $t AND IFNULL(s.track_variation, '') = $v AND IFNULL(s.game_name, '') = $g
                  AND ($c IS NULL OR s.car = $c) AND s.id != $x
                  AND EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.valid = 1)
                  AND ($w IS NULL OR $w = EXISTS (SELECT 1 FROM telemetry tw WHERE tw.session_id = s.id AND tw.rain_density > 0.05))
                ORDER BY s.id DESC LIMIT $n";
            cmd.Parameters.AddWithValue("$w", wet is bool w ? (w ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("$t", track ?? "");
            cmd.Parameters.AddWithValue("$v", variation ?? "");
            cmd.Parameters.AddWithValue("$g", game ?? "");
            cmd.Parameters.AddWithValue("$c", (object?)car ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$x", excludeSessionId);
            cmd.Parameters.AddWithValue("$n", limit);
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetInt32(0));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] GetCoachHistorySessions: {ex.Message}");
        }
        return ids;
    }

    /// <summary>
    /// De telemetrie van een sessie in volgorde, als meetmomenten voor de coach.
    /// Leest via een eigen alleen-lezen verbinding: kan op de achtergrond.
    /// </summary>
    public List<CoachSample> ReadCoachSamples(int sessionId)
    {
        var samples = new List<CoachSample>();
        try
        {
            using var conn = CreateReadConnection();
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                SELECT IFNULL(lap_distance, -1), IFNULL(lap_time, -1), IFNULL(speed, 0),
                       IFNULL(throttle, 0), IFNULL(brake, 0), IFNULL(steering, 0), IFNULL(gear, 0),
                       IFNULL(world_pos_x, 0), IFNULL(world_pos_z, 0),
                       IFNULL(lap_invalidated, 0), IFNULL(pit_mode, 0),
                       IFNULL(terrain_fl, 0), IFNULL(terrain_fr, 0), IFNULL(terrain_rl, 0), IFNULL(terrain_rr, 0),
                       local_accel_x, local_accel_z, local_accel_y
                FROM telemetry WHERE session_id = $id ORDER BY id";
            cmd.Parameters.AddWithValue("$id", sessionId);
            using var r = cmd.ExecuteReader();
            var terrain = new uint[4];
            while (r.Read())
            {
                // What the wheels were on (AMS2): a pass over the grass or across the run-off is no best to coach towards.
                for (int i = 0; i < 4; i++) terrain[i] = (uint)Math.Max(0, r.GetInt32(11 + i));
                samples.Add(new CoachSample(
                    (float)r.GetDouble(0), (float)r.GetDouble(1), (float)r.GetDouble(2),
                    (float)r.GetDouble(3), (float)r.GetDouble(4), (float)r.GetDouble(5), r.GetInt32(6),
                    (float)r.GetDouble(7), (float)r.GetDouble(8),
                    r.GetInt32(9) != 0, r.GetInt32(10) != 0,
                    OffTrack: TrackSurface.IsOff(terrain), Wide: TrackSurface.IsWide(terrain),
                    LatAccel: r.IsDBNull(15) ? float.NaN : (float)r.GetDouble(15),
                    LonAccel: r.IsDBNull(16) ? float.NaN : (float)r.GetDouble(16),
                    VertAccel: r.IsDBNull(17) ? float.NaN : (float)r.GetDouble(17)));
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LocalStore] ReadCoachSamples({sessionId}): {ex.Message}");
        }
        return samples;
    }
}
