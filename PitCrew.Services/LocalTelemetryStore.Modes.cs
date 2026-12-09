using System.Data.SQLite;
using System.Globalization;
using System.Text.Json;

namespace PitCrewSharp.Services;

/// <summary>
/// De destructie- en rally-modus lokaal (0.8.3): runs en proeven worden hier bewaard, zodat een
/// volgende proef op dezelfde plek tegen je beste tijd kan rijden en je beste destructie-score per
/// level bekend is. Sinds 0.8.4 gaan ze ook naar de server, voor de ranglijsten (POST /api/destruction/runs en
/// /api/rally/stages): external_ref is een GUID, synced zegt of hij al verstuurd is (zoals bij drift_runs).
/// </summary>
public partial class LocalTelemetryStore
{
    private void EnsureModeTables()
    {
        const string schema = @"
            CREATE TABLE IF NOT EXISTS destruction_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER,
                game_name TEXT,
                track_name TEXT,
                car_name TEXT,
                destruction_points REAL NOT NULL DEFAULT 0,
                style_points REAL NOT NULL DEFAULT 0,
                best_combo_points REAL NOT NULL DEFAULT 0,
                tricks INTEGER NOT NULL DEFAULT 0,
                jumps INTEGER NOT NULL DEFAULT 0,
                flips INTEGER NOT NULL DEFAULT 0,
                rolls INTEGER NOT NULL DEFAULT 0,
                parts_lost INTEGER NOT NULL DEFAULT 0,
                crushes INTEGER NOT NULL DEFAULT 0,
                rollovers INTEGER NOT NULL DEFAULT 0,
                longest_air REAL NOT NULL DEFAULT 0,
                highest_air REAL NOT NULL DEFAULT 0,
                max_destruction REAL NOT NULL DEFAULT 0,
                duration_seconds REAL NOT NULL DEFAULT 0,
                damage_dealt REAL NOT NULL DEFAULT 0,
                cars_wrecked INTEGER NOT NULL DEFAULT 0,
                started_at TEXT NOT NULL,
                external_ref TEXT,
                synced INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_destruction_runs_track ON destruction_runs(track_name, game_name);
            CREATE TABLE IF NOT EXISTS rally_stages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER,
                game_name TEXT,
                track_name TEXT,
                car_name TEXT,
                stage_time REAL NOT NULL,
                distance REAL NOT NULL DEFAULT 0,
                stage_length REAL,
                avg_speed_kmh REAL NOT NULL DEFAULT 0,
                top_speed_kmh REAL NOT NULL DEFAULT 0,
                hits INTEGER NOT NULL DEFAULT 0,
                worst_condition INTEGER NOT NULL DEFAULT 0,
                game_timed INTEGER NOT NULL DEFAULT 0,
                splits TEXT NOT NULL DEFAULT '[]',
                started_at TEXT NOT NULL,
                external_ref TEXT,
                synced INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_rally_stages_track ON rally_stages(game_name, track_name);";
        AddMissingColumns(schema);
        using var cmd = new SQLiteCommand(schema, _connection);
        cmd.ExecuteNonQuery();
        // 0.8.4: naar de server voor de ranglijsten. Runs van daarvoor krijgen hier een eigen ref en gaan ook mee.
        foreach (var table in new[] { "destruction_runs", "rally_stages" })
        {
            using var refs = new SQLiteCommand(
                $"UPDATE {table} SET external_ref = lower(hex(randomblob(16))) WHERE external_ref IS NULL", _connection);
            refs.ExecuteNonQuery();
        }
    }

    public void SaveDestructionRun(DestructionRunRecord run)
    {
        if (_connection == null) return;
        using var cmd = new SQLiteCommand(@"
            INSERT INTO destruction_runs (session_id, game_name, track_name, car_name, destruction_points,
                style_points, best_combo_points, tricks, jumps, flips, rolls, parts_lost, crushes, rollovers,
                longest_air, highest_air, max_destruction, duration_seconds, started_at, damage_dealt, cars_wrecked,
                external_ref)
            VALUES (@session, @game, @track, @car, @destruction, @style, @combo, @tricks, @jumps, @flips, @rolls,
                @parts, @crushes, @rollovers, @longestAir, @highestAir, @maxDestruction, @duration, @startedAt,
                @dealt, @wrecked, @ref)",
            _connection);
        cmd.Parameters.AddWithValue("@ref", run.ExternalRef);
        cmd.Parameters.AddWithValue("@session", run.SessionId > 0 ? run.SessionId : DBNull.Value);
        cmd.Parameters.AddWithValue("@game", run.GameName);
        cmd.Parameters.AddWithValue("@track", run.TrackName);
        cmd.Parameters.AddWithValue("@car", run.CarName);
        cmd.Parameters.AddWithValue("@destruction", run.DestructionPoints);
        cmd.Parameters.AddWithValue("@style", run.StylePoints);
        cmd.Parameters.AddWithValue("@combo", run.BestComboPoints);
        cmd.Parameters.AddWithValue("@tricks", run.Tricks);
        cmd.Parameters.AddWithValue("@jumps", run.Jumps);
        cmd.Parameters.AddWithValue("@flips", run.Flips);
        cmd.Parameters.AddWithValue("@rolls", run.Rolls);
        cmd.Parameters.AddWithValue("@parts", run.PartsLost);
        cmd.Parameters.AddWithValue("@crushes", run.Crushes);
        cmd.Parameters.AddWithValue("@rollovers", run.Rollovers);
        cmd.Parameters.AddWithValue("@longestAir", run.LongestAir);
        cmd.Parameters.AddWithValue("@highestAir", run.HighestAir);
        cmd.Parameters.AddWithValue("@maxDestruction", run.MaxDestruction);
        cmd.Parameters.AddWithValue("@duration", run.DurationSeconds);
        cmd.Parameters.AddWithValue("@startedAt", run.StartedAtUtc.ToString("o"));
        cmd.Parameters.AddWithValue("@dealt", run.DamageDealt);
        cmd.Parameters.AddWithValue("@wrecked", run.CarsWrecked);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Beste totaal (sloop + stijl) van eerdere destructie-runs op dit level.</summary>
    public double GetBestDestructionTotal(string trackName, string gameName)
    {
        if (_connection == null) return 0;
        using var cmd = new SQLiteCommand(
            "SELECT COALESCE(MAX(destruction_points + style_points), 0) FROM destruction_runs " +
            "WHERE track_name = @track AND game_name = @game", _connection);
        cmd.Parameters.AddWithValue("@track", trackName);
        cmd.Parameters.AddWithValue("@game", gameName);
        return Convert.ToDouble(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    public void SaveRallyStage(RallyStageRecord stage)
    {
        if (_connection == null) return;
        using var cmd = new SQLiteCommand(@"
            INSERT INTO rally_stages (session_id, game_name, track_name, car_name, stage_time, distance, stage_length,
                avg_speed_kmh, top_speed_kmh, hits, worst_condition, game_timed, splits, started_at, external_ref)
            VALUES (@session, @game, @track, @car, @time, @distance, @length, @avg, @top, @hits, @condition,
                @gameTimed, @splits, @startedAt, @ref)", _connection);
        cmd.Parameters.AddWithValue("@ref", stage.ExternalRef);
        cmd.Parameters.AddWithValue("@session", stage.SessionId > 0 ? stage.SessionId : DBNull.Value);
        cmd.Parameters.AddWithValue("@game", stage.GameName);
        cmd.Parameters.AddWithValue("@track", stage.TrackName);
        cmd.Parameters.AddWithValue("@car", stage.CarName);
        cmd.Parameters.AddWithValue("@time", stage.StageTime);
        cmd.Parameters.AddWithValue("@distance", stage.Distance);
        cmd.Parameters.AddWithValue("@length", double.IsNaN(stage.StageLength) ? DBNull.Value : stage.StageLength);
        cmd.Parameters.AddWithValue("@avg", stage.AverageSpeedKmh);
        cmd.Parameters.AddWithValue("@top", stage.TopSpeedKmh);
        cmd.Parameters.AddWithValue("@hits", stage.Hits);
        cmd.Parameters.AddWithValue("@condition", stage.WorstCondition);
        cmd.Parameters.AddWithValue("@gameTimed", stage.GameTimed ? 1 : 0);
        cmd.Parameters.AddWithValue("@splits", JsonSerializer.Serialize(stage.Splits));
        cmd.Parameters.AddWithValue("@startedAt", stage.StartedAtUtc.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Destructie-runs die nog niet op de server staan.</summary>
    public List<DestructionRunRecord> GetUnsyncedDestructionRuns()
    {
        var runs = new List<DestructionRunRecord>();
        if (_connection == null) return runs;
        using var cmd = new SQLiteCommand(@"
            SELECT external_ref, COALESCE(game_name, ''), COALESCE(track_name, ''), COALESCE(car_name, ''),
                   destruction_points, style_points, best_combo_points, tricks, jumps, flips, rolls, parts_lost, crushes,
                   rollovers, longest_air, highest_air, max_destruction, duration_seconds, started_at, damage_dealt,
                   cars_wrecked
            FROM destruction_runs WHERE synced = 0 AND external_ref IS NOT NULL ORDER BY id", _connection);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            runs.Add(new DestructionRunRecord
            {
                ExternalRef = r.GetString(0), GameName = r.GetString(1), TrackName = r.GetString(2), CarName = r.GetString(3),
                DestructionPoints = r.GetDouble(4), StylePoints = r.GetDouble(5), BestComboPoints = r.GetDouble(6),
                Tricks = r.GetInt32(7), Jumps = r.GetInt32(8), Flips = r.GetInt32(9), Rolls = r.GetInt32(10),
                PartsLost = r.GetInt32(11), Crushes = r.GetInt32(12), Rollovers = r.GetInt32(13),
                LongestAir = r.GetDouble(14), HighestAir = r.GetDouble(15), MaxDestruction = r.GetDouble(16),
                DurationSeconds = r.GetDouble(17), StartedAtUtc = ParseUtc(r.GetString(18)),
                DamageDealt = r.GetDouble(19), CarsWrecked = r.GetInt32(20),
            });
        }
        return runs;
    }

    /// <summary>Rallyproeven die nog niet op de server staan.</summary>
    public List<RallyStageRecord> GetUnsyncedRallyStages()
    {
        var stages = new List<RallyStageRecord>();
        if (_connection == null) return stages;
        using var cmd = new SQLiteCommand(@"
            SELECT external_ref, COALESCE(game_name, ''), COALESCE(track_name, ''), COALESCE(car_name, ''), stage_time,
                   distance, stage_length, avg_speed_kmh, top_speed_kmh, hits, worst_condition, game_timed, splits, started_at
            FROM rally_stages WHERE synced = 0 AND external_ref IS NOT NULL ORDER BY id", _connection);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            float[] splits;
            try { splits = JsonSerializer.Deserialize<float[]>(r.GetString(12)) ?? Array.Empty<float>(); }
            catch (JsonException) { splits = Array.Empty<float>(); }
            stages.Add(new RallyStageRecord
            {
                ExternalRef = r.GetString(0), GameName = r.GetString(1), TrackName = r.GetString(2), CarName = r.GetString(3),
                StageTime = r.GetDouble(4), Distance = r.GetDouble(5), StageLength = r.IsDBNull(6) ? double.NaN : r.GetDouble(6),
                AverageSpeedKmh = r.GetDouble(7), TopSpeedKmh = r.GetDouble(8), Hits = r.GetInt32(9),
                WorstCondition = r.GetInt32(10), GameTimed = r.GetInt32(11) != 0, Splits = splits,
                StartedAtUtc = ParseUtc(r.GetString(13)),
            });
        }
        return stages;
    }

    public void MarkDestructionRunSynced(string externalRef) => MarkModeSynced("destruction_runs", externalRef);
    public void MarkRallyStageSynced(string externalRef) => MarkModeSynced("rally_stages", externalRef);

    private void MarkModeSynced(string table, string externalRef)
    {
        if (_connection == null) return;
        using var cmd = new SQLiteCommand($"UPDATE {table} SET synced = 1 WHERE external_ref = @ref", _connection);
        cmd.Parameters.AddWithValue("@ref", externalRef);
        cmd.ExecuteNonQuery();
    }

    private static DateTime ParseUtc(string value) =>
        DateTime.TryParse(value, null, DateTimeStyles.RoundtripKind, out var at) ? at : DateTime.UtcNow;

    /// <summary>
    /// De snelste eerdere proef op deze plek (game + proef), met tussentijden; null als er nog geen is.
    /// Alleen proeven die de game zelf timede of die even lang waren: zelf getimede BeamNG-ritten
    /// van een andere lengte zijn geen vergelijking.
    /// </summary>
    public RallyStageRecord? GetBestRallyStage(string gameName, string trackName)
    {
        if (_connection == null) return null;
        using var cmd = new SQLiteCommand(@"
            SELECT stage_time, distance, stage_length, splits FROM rally_stages
            WHERE game_name = @game AND track_name = @track AND game_timed = 1
            ORDER BY stage_time ASC LIMIT 1", _connection);
        cmd.Parameters.AddWithValue("@game", gameName);
        cmd.Parameters.AddWithValue("@track", trackName);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        float[] splits;
        try { splits = JsonSerializer.Deserialize<float[]>(r.GetString(3)) ?? Array.Empty<float>(); }
        catch (JsonException) { splits = Array.Empty<float>(); }
        return new RallyStageRecord
        {
            GameName = gameName,
            TrackName = trackName,
            StageTime = r.GetDouble(0),
            Distance = r.GetDouble(1),
            StageLength = r.IsDBNull(2) ? double.NaN : r.GetDouble(2),
            Splits = splits,
            GameTimed = true,
        };
    }
}

public sealed class DestructionRunRecord
{
    /// <summary>Uniek per run: de server werkt een tweede upload hiermee bij in plaats van hem dubbel te tellen.</summary>
    public string ExternalRef { get; set; } = Guid.NewGuid().ToString("N");
    public int SessionId { get; set; }
    public string GameName { get; set; } = "";
    public string TrackName { get; set; } = "";
    public string CarName { get; set; } = "";
    public double DestructionPoints { get; set; }
    public double StylePoints { get; set; }
    public double BestComboPoints { get; set; }
    public int Tricks { get; set; }
    public int Jumps { get; set; }
    public int Flips { get; set; }
    public int Rolls { get; set; }
    public int PartsLost { get; set; }
    public int Crushes { get; set; }
    /// <summary>Schade die andere auto's door jou opliepen (BeamNG-eenheid, PCB6).</summary>
    public double DamageDealt { get; set; }
    public int CarsWrecked { get; set; }
    public int Rollovers { get; set; }
    public double LongestAir { get; set; }
    public double HighestAir { get; set; }
    public double MaxDestruction { get; set; }
    public double DurationSeconds { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>De vorm die POST /api/destruction/runs verwacht.</summary>
    public object ToUploadPayload() => new
    {
        external_ref = ExternalRef,
        game_name = GameName,
        track_name = TrackName,
        car_name = CarName,
        destruction_points = Math.Round(DestructionPoints),
        style_points = Math.Round(StylePoints),
        best_combo_points = Math.Round(BestComboPoints),
        tricks = Tricks, jumps = Jumps, flips = Flips, rolls = Rolls,
        parts_lost = PartsLost, crushes = Crushes, rollovers = Rollovers,
        damage_dealt = Math.Round(DamageDealt),
        cars_wrecked = CarsWrecked,
        longest_air = Math.Round(LongestAir, 2),
        highest_air = Math.Round(HighestAir, 2),
        max_destruction = Math.Round(MaxDestruction, 3),
        duration_seconds = Math.Round(DurationSeconds, 1),
        started_at = StartedAtUtc.ToString("o"),
    };
}

public sealed class RallyStageRecord
{
    /// <summary>Uniek per proef (zie <see cref="DestructionRunRecord.ExternalRef"/>).</summary>
    public string ExternalRef { get; set; } = Guid.NewGuid().ToString("N");
    public int SessionId { get; set; }
    public string GameName { get; set; } = "";
    public string TrackName { get; set; } = "";
    public string CarName { get; set; } = "";
    public double StageTime { get; set; }
    public double Distance { get; set; }
    public double StageLength { get; set; } = double.NaN;
    public double AverageSpeedKmh { get; set; }
    public double TopSpeedKmh { get; set; }
    public int Hits { get; set; }
    public int WorstCondition { get; set; }
    public bool GameTimed { get; set; }
    public float[] Splits { get; set; } = Array.Empty<float>();
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>De vorm die POST /api/rally/stages verwacht.</summary>
    public object ToUploadPayload() => new
    {
        external_ref = ExternalRef,
        game_name = GameName,
        track_name = TrackName,
        car_name = CarName,
        stage_time = Math.Round(StageTime, 3),
        distance = Math.Round(Distance, 1),
        stage_length = double.IsNaN(StageLength) ? (double?)null : Math.Round(StageLength, 1),
        avg_speed_kmh = Math.Round(AverageSpeedKmh, 1),
        top_speed_kmh = Math.Round(TopSpeedKmh, 1),
        hits = Hits,
        game_timed = GameTimed,
        started_at = StartedAtUtc.ToString("o"),
    };
}
