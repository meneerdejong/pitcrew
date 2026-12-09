using System.Data.SQLite;

namespace PitCrewSharp.Services;

/// <summary>
/// Drift-runs lokaal: eerst hier opgeslagen, daarna bij de sync naar de server.
/// Zo gaat een run niet verloren als je offline rijdt of niet bent ingelogd.
/// external_ref is een GUID; de server gebruikt die om een tweede upload van
/// dezelfde run bij te werken in plaats van te dupliceren.
/// </summary>
public partial class LocalTelemetryStore
{
    private void EnsureDriftTables()
    {
        // Runs van voor 0.8.2 kennen de bonus nog niet, van voor 0.8.3 de schade (BeamNG): AddMissingColumns zet ze erbij.
        const string schema = @"
            CREATE TABLE IF NOT EXISTS drift_runs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                external_ref TEXT NOT NULL UNIQUE,
                session_id INTEGER,
                game_name TEXT,
                track_name TEXT,
                car_name TEXT,
                total_points REAL NOT NULL DEFAULT 0,
                best_chain_points REAL NOT NULL DEFAULT 0,
                chains_banked INTEGER NOT NULL DEFAULT 0,
                chains_lost INTEGER NOT NULL DEFAULT 0,
                transitions INTEGER NOT NULL DEFAULT 0,
                spins INTEGER NOT NULL DEFAULT 0,
                hits INTEGER NOT NULL DEFAULT 0,
                drift_seconds REAL NOT NULL DEFAULT 0,
                duration_seconds REAL NOT NULL DEFAULT 0,
                avg_angle REAL NOT NULL DEFAULT 0,
                max_angle REAL NOT NULL DEFAULT 0,
                max_speed_kmh REAL NOT NULL DEFAULT 0,
                bonus_points REAL NOT NULL DEFAULT 0,
                near_misses INTEGER NOT NULL DEFAULT 0,
                full_360s INTEGER NOT NULL DEFAULT 0,
                tandem_seconds REAL NOT NULL DEFAULT 0,
                closest_wall REAL,
                parts_lost INTEGER NOT NULL DEFAULT 0,
                crashes INTEGER NOT NULL DEFAULT 0,
                damage_points REAL NOT NULL DEFAULT 0,
                started_at TEXT NOT NULL,
                synced INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_drift_runs_track ON drift_runs(track_name, game_name);";
        AddMissingColumns(schema);
        using var cmd = new SQLiteCommand(schema, _connection);
        cmd.ExecuteNonQuery();
    }

    public void SaveDriftRun(DriftRunRecord run)
    {
        if (_connection == null) return;
        using var cmd = new SQLiteCommand(@"
            INSERT INTO drift_runs (external_ref, session_id, game_name, track_name, car_name, total_points,
                best_chain_points, chains_banked, chains_lost, transitions, spins, hits, drift_seconds,
                duration_seconds, avg_angle, max_angle, max_speed_kmh, bonus_points, near_misses,
                full_360s, tandem_seconds, closest_wall, parts_lost, crashes, damage_points, started_at, synced)
            VALUES (@ref, @session, @game, @track, @car, @total, @best, @banked, @lost, @transitions, @spins,
                @hits, @driftSeconds, @duration, @avgAngle, @maxAngle, @maxSpeed, @bonus, @nearMisses,
                @full360s, @tandemSeconds, @closestWall, @partsLost, @crashes, @damagePoints, @startedAt, 0)", _connection);
        cmd.Parameters.AddWithValue("@partsLost", run.PartsLost);
        cmd.Parameters.AddWithValue("@crashes", run.Crashes);
        cmd.Parameters.AddWithValue("@damagePoints", run.DamagePoints);
        cmd.Parameters.AddWithValue("@ref", run.ExternalRef);
        cmd.Parameters.AddWithValue("@session", run.SessionId > 0 ? run.SessionId : DBNull.Value);
        cmd.Parameters.AddWithValue("@game", run.GameName);
        cmd.Parameters.AddWithValue("@track", run.TrackName);
        cmd.Parameters.AddWithValue("@car", run.CarName);
        cmd.Parameters.AddWithValue("@total", run.TotalPoints);
        cmd.Parameters.AddWithValue("@best", run.BestChainPoints);
        cmd.Parameters.AddWithValue("@banked", run.ChainsBanked);
        cmd.Parameters.AddWithValue("@lost", run.ChainsLost);
        cmd.Parameters.AddWithValue("@transitions", run.Transitions);
        cmd.Parameters.AddWithValue("@spins", run.Spins);
        cmd.Parameters.AddWithValue("@hits", run.Hits);
        cmd.Parameters.AddWithValue("@driftSeconds", run.DriftSeconds);
        cmd.Parameters.AddWithValue("@duration", run.DurationSeconds);
        cmd.Parameters.AddWithValue("@avgAngle", run.AverageAngle);
        cmd.Parameters.AddWithValue("@maxAngle", run.MaxAngle);
        cmd.Parameters.AddWithValue("@maxSpeed", run.MaxSpeedKmh);
        cmd.Parameters.AddWithValue("@bonus", run.BonusPoints);
        cmd.Parameters.AddWithValue("@nearMisses", run.NearMisses);
        cmd.Parameters.AddWithValue("@full360s", run.Full360s);
        cmd.Parameters.AddWithValue("@tandemSeconds", run.TandemSeconds);
        // Niets gemeten blijft leeg; nul zou "raakte de muur" betekenen.
        cmd.Parameters.AddWithValue("@closestWall",
            double.IsNaN(run.ClosestWall) ? DBNull.Value : run.ClosestWall);
        cmd.Parameters.AddWithValue("@startedAt", run.StartedAtUtc.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public List<DriftRunRecord> GetUnsyncedDriftRuns()
    {
        var runs = new List<DriftRunRecord>();
        if (_connection == null) return runs;
        using var cmd = new SQLiteCommand(@"
            SELECT external_ref, COALESCE(session_id, 0), COALESCE(game_name, ''), COALESCE(track_name, ''),
                   COALESCE(car_name, ''), total_points, best_chain_points, chains_banked, chains_lost,
                   transitions, spins, hits, drift_seconds, duration_seconds, avg_angle, max_angle,
                   max_speed_kmh, bonus_points, near_misses, full_360s, tandem_seconds, closest_wall,
                   started_at, parts_lost, crashes, damage_points
            FROM drift_runs WHERE synced = 0 ORDER BY id", _connection);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            runs.Add(new DriftRunRecord
            {
                ExternalRef = r.GetString(0),
                SessionId = Convert.ToInt32(r.GetValue(1)),
                GameName = r.GetString(2),
                TrackName = r.GetString(3),
                CarName = r.GetString(4),
                TotalPoints = r.GetDouble(5),
                BestChainPoints = r.GetDouble(6),
                ChainsBanked = r.GetInt32(7),
                ChainsLost = r.GetInt32(8),
                Transitions = r.GetInt32(9),
                Spins = r.GetInt32(10),
                Hits = r.GetInt32(11),
                DriftSeconds = r.GetDouble(12),
                DurationSeconds = r.GetDouble(13),
                AverageAngle = r.GetDouble(14),
                MaxAngle = r.GetDouble(15),
                MaxSpeedKmh = r.GetDouble(16),
                BonusPoints = r.GetDouble(17),
                NearMisses = r.GetInt32(18),
                Full360s = r.GetInt32(19),
                TandemSeconds = r.GetDouble(20),
                ClosestWall = r.IsDBNull(21) ? double.NaN : r.GetDouble(21),
                StartedAtUtc = DateTime.TryParse(r.GetString(22), null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var started) ? started : DateTime.UtcNow,
                PartsLost = r.GetInt32(23),
                Crashes = r.GetInt32(24),
                DamagePoints = r.GetDouble(25),
            });
        }
        return runs;
    }

    public void MarkDriftRunSynced(string externalRef)
    {
        if (_connection == null) return;
        using var cmd = new SQLiteCommand("UPDATE drift_runs SET synced = 1 WHERE external_ref = @ref", _connection);
        cmd.Parameters.AddWithValue("@ref", externalRef);
        cmd.ExecuteNonQuery();
    }

}

public sealed class DriftRunRecord
{
    public string ExternalRef { get; set; } = Guid.NewGuid().ToString("N");
    public int SessionId { get; set; }
    public string GameName { get; set; } = "";
    public string TrackName { get; set; } = "";
    public string CarName { get; set; } = "";
    public double TotalPoints { get; set; }
    public double BestChainPoints { get; set; }
    public int ChainsBanked { get; set; }
    public int ChainsLost { get; set; }
    public int Transitions { get; set; }
    public int Spins { get; set; }
    public int Hits { get; set; }
    public double DriftSeconds { get; set; }
    public double DurationSeconds { get; set; }
    public double AverageAngle { get; set; }
    public double MaxAngle { get; set; }
    public double MaxSpeedKmh { get; set; }
    /// <summary>Deel van de punten dat van krap rijden komt (muur en tandem).</summary>
    public double BonusPoints { get; set; }
    public int NearMisses { get; set; }
    /// <summary>Hele slagen die netjes afliepen; spins tellen apart.</summary>
    public int Full360s { get; set; }
    public double TandemSeconds { get; set; }
    /// <summary>Kleinste gemeten ruimte tot een muur (m); NaN als de game niet meet.</summary>
    public double ClosestWall { get; set; } = double.NaN;
    /// <summary>Plaatwerkdelen die er tijdens een ketting af gingen (BeamNG).</summary>
    public int PartsLost { get; set; }
    /// <summary>Kettingen die eindigden met een wiel uit het lood, eraf of lek.</summary>
    public int Crashes { get; set; }
    /// <summary>Deel van de bonus dat van schade komt (verloren delen en plaatwerk).</summary>
    public double DamagePoints { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>De vorm die POST /api/drift/runs verwacht.</summary>
    public object ToUploadPayload() => new
    {
        external_ref = ExternalRef,
        game_name = GameName,
        track_name = TrackName,
        car_name = CarName,
        total_points = Math.Round(TotalPoints),
        best_chain_points = Math.Round(BestChainPoints),
        chains_banked = ChainsBanked,
        chains_lost = ChainsLost,
        transitions = Transitions,
        spins = Spins,
        hits = Hits,
        drift_seconds = Math.Round(DriftSeconds, 2),
        duration_seconds = Math.Round(DurationSeconds, 1),
        avg_angle = Math.Round(AverageAngle, 1),
        max_angle = Math.Round(MaxAngle, 1),
        max_speed_kmh = Math.Round(MaxSpeedKmh, 1),
        bonus_points = Math.Round(BonusPoints),
        near_misses = NearMisses,
        full_360s = Full360s,
        tandem_seconds = Math.Round(TandemSeconds, 2),
        closest_wall = double.IsNaN(ClosestWall) ? (double?)null : Math.Round(ClosestWall, 2),
        parts_lost = PartsLost,
        crashes = Crashes,
        damage_points = Math.Round(DamagePoints),
        started_at = StartedAtUtc.ToString("o"),
    };
}
