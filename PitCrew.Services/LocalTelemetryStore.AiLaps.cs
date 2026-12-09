using System.Data.SQLite;
using System.Text.Json;
using PitCrewSharp.Core.Championship;

namespace PitCrewSharp.Services;

/// <summary>
/// The laps of the AI next to the skills AMS2 gave them, and the player's own laps in the same session (AiLapLog, 22 October
/// 2026). What a race_skill is worth in lap time is learnt from these; tools/champ-sim --ai-laps reads them. The skills of a
/// driver go in whole as JSON (by their XML names), the four that matter most also as columns for queries. Since 23 October
/// also the duel laps of races (ai_duels): what AMS2 does with aggression and defending is learnt from those.
/// </summary>
public partial class LocalTelemetryStore
{
    private void EnsureAiLapTables()
    {
        const string schema = @"
            CREATE TABLE IF NOT EXISTS ai_laps (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER,
                recorded_at TEXT NOT NULL,
                session_type TEXT,
                track_name TEXT,
                track_variation TEXT,
                car_class TEXT,
                car_name TEXT,
                driver_name TEXT NOT NULL,
                is_player INTEGER NOT NULL DEFAULT 0,
                lap INTEGER NOT NULL,
                lap_time REAL NOT NULL,
                invalid INTEGER NOT NULL DEFAULT 0,
                pit_lap INTEGER NOT NULL DEFAULT 0,
                seen_whole INTEGER NOT NULL DEFAULT 0,
                traffic REAL,
                position INTEGER,
                rain_density REAL,
                ambient_temp REAL,
                track_temp REAL,
                ai_file TEXT,
                ai_file_written_at TEXT,
                ai_ambiguous INTEGER NOT NULL DEFAULT 0,
                race_skill REAL,
                qualifying_skill REAL,
                consistency REAL,
                avoidance_of_mistakes REAL,
                skills TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_ai_laps_session ON ai_laps(session_id);
            CREATE INDEX IF NOT EXISTS idx_ai_laps_combo ON ai_laps(track_name, track_variation, car_class);
            CREATE TABLE IF NOT EXISTS ai_duels (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                session_id INTEGER,
                recorded_at TEXT NOT NULL,
                track_name TEXT,
                track_variation TEXT,
                car_class TEXT,
                lap INTEGER NOT NULL,
                attacker TEXT NOT NULL,
                defender TEXT NOT NULL,
                attacker_is_player INTEGER NOT NULL DEFAULT 0,
                defender_is_player INTEGER NOT NULL DEFAULT 0,
                gap_before REAL NOT NULL,
                gap_after REAL NOT NULL,
                passed INTEGER NOT NULL,
                attacker_lap REAL,
                defender_lap REAL,
                pit INTEGER NOT NULL DEFAULT 0,
                invalid INTEGER NOT NULL DEFAULT 0,
                attacker_aggression REAL,
                attacker_race_skill REAL,
                defender_defending REAL,
                defender_race_skill REAL,
                attacker_file TEXT,
                defender_file TEXT,
                attacker_skills TEXT,
                defender_skills TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_ai_duels_session ON ai_duels(session_id);";
        AddMissingColumns(schema);
        using var cmd = new SQLiteCommand(schema, _connection);
        cmd.ExecuteNonQuery();
    }

    public void SaveAiLap(AiLapRecord lap)
    {
        if (_connection == null) return;
        using var cmd = new SQLiteCommand(@"
            INSERT INTO ai_laps (session_id, recorded_at, session_type, track_name, track_variation, car_class, car_name,
                driver_name, is_player, lap, lap_time, invalid, pit_lap, seen_whole, traffic, position, rain_density,
                ambient_temp, track_temp, ai_file, ai_file_written_at, ai_ambiguous, race_skill, qualifying_skill,
                consistency, avoidance_of_mistakes, skills)
            VALUES (@session, @at, @type, @track, @variation, @class, @car, @driver, @player, @lap, @time, @invalid, @pit,
                @whole, @traffic, @position, @rain, @ambient, @trackTemp, @file, @fileAt, @ambiguous, @race, @quali,
                @consistency, @mistakes, @skills)", _connection);
        float? Skill(string xml) => lap.Skills != null && lap.Skills.TryGetValue(xml, out var v) ? v : null;
        object Db(object? v) => v ?? DBNull.Value;
        cmd.Parameters.AddWithValue("@session", lap.SessionId > 0 ? lap.SessionId : DBNull.Value);
        cmd.Parameters.AddWithValue("@at", lap.AtUtc.ToString("o"));
        cmd.Parameters.AddWithValue("@type", lap.SessionType);
        cmd.Parameters.AddWithValue("@track", lap.Track);
        cmd.Parameters.AddWithValue("@variation", lap.TrackVariation);
        cmd.Parameters.AddWithValue("@class", lap.CarClass);
        cmd.Parameters.AddWithValue("@car", lap.CarName);
        cmd.Parameters.AddWithValue("@driver", lap.DriverName);
        cmd.Parameters.AddWithValue("@player", lap.IsPlayer ? 1 : 0);
        cmd.Parameters.AddWithValue("@lap", lap.Lap);
        cmd.Parameters.AddWithValue("@time", lap.LapTime);
        cmd.Parameters.AddWithValue("@invalid", lap.Invalid ? 1 : 0);
        cmd.Parameters.AddWithValue("@pit", lap.PitLap ? 1 : 0);
        cmd.Parameters.AddWithValue("@whole", lap.SeenWhole ? 1 : 0);
        cmd.Parameters.AddWithValue("@traffic", lap.Traffic);
        cmd.Parameters.AddWithValue("@position", lap.Position);
        cmd.Parameters.AddWithValue("@rain", lap.RainDensity);
        cmd.Parameters.AddWithValue("@ambient", lap.AmbientTemp);
        cmd.Parameters.AddWithValue("@trackTemp", lap.TrackTemp);
        cmd.Parameters.AddWithValue("@file", Db(lap.AiFile));
        cmd.Parameters.AddWithValue("@fileAt", Db(lap.AiFileWrittenUtc?.ToString("o")));
        cmd.Parameters.AddWithValue("@ambiguous", lap.AiAmbiguous ? 1 : 0);
        cmd.Parameters.AddWithValue("@race", Db(Skill("race_skill")));
        cmd.Parameters.AddWithValue("@quali", Db(Skill("qualifying_skill")));
        cmd.Parameters.AddWithValue("@consistency", Db(Skill("consistency")));
        cmd.Parameters.AddWithValue("@mistakes", Db(Skill("avoidance_of_mistakes")));
        cmd.Parameters.AddWithValue("@skills", Db(lap.Skills == null ? null : JsonSerializer.Serialize(lap.Skills)));
        cmd.ExecuteNonQuery();
    }

    public void SaveAiDuel(AiDuelRecord duel)
    {
        if (_connection == null) return;
        using var cmd = new SQLiteCommand(@"
            INSERT INTO ai_duels (session_id, recorded_at, track_name, track_variation, car_class, lap, attacker, defender,
                attacker_is_player, defender_is_player, gap_before, gap_after, passed, attacker_lap, defender_lap, pit, invalid,
                attacker_aggression, attacker_race_skill, defender_defending, defender_race_skill, attacker_file, defender_file,
                attacker_skills, defender_skills)
            VALUES (@session, @at, @track, @variation, @class, @lap, @attacker, @defender, @attackerPlayer, @defenderPlayer,
                @gapBefore, @gapAfter, @passed, @attackerLap, @defenderLap, @pit, @invalid, @aggression, @attackerSkill,
                @defending, @defenderSkill, @attackerFile, @defenderFile, @attackerSkills, @defenderSkills)", _connection);
        static object Skill(IReadOnlyDictionary<string, float>? skills, string xml) =>
            skills != null && skills.TryGetValue(xml, out var v) ? v : DBNull.Value;
        static object Json(IReadOnlyDictionary<string, float>? skills) => skills == null ? DBNull.Value : JsonSerializer.Serialize(skills);
        cmd.Parameters.AddWithValue("@session", duel.SessionId > 0 ? duel.SessionId : DBNull.Value);
        cmd.Parameters.AddWithValue("@at", duel.AtUtc.ToString("o"));
        cmd.Parameters.AddWithValue("@track", duel.Track);
        cmd.Parameters.AddWithValue("@variation", duel.TrackVariation);
        cmd.Parameters.AddWithValue("@class", duel.CarClass);
        cmd.Parameters.AddWithValue("@lap", duel.Lap);
        cmd.Parameters.AddWithValue("@attacker", duel.Attacker);
        cmd.Parameters.AddWithValue("@defender", duel.Defender);
        cmd.Parameters.AddWithValue("@attackerPlayer", duel.AttackerIsPlayer ? 1 : 0);
        cmd.Parameters.AddWithValue("@defenderPlayer", duel.DefenderIsPlayer ? 1 : 0);
        cmd.Parameters.AddWithValue("@gapBefore", duel.GapBefore);
        cmd.Parameters.AddWithValue("@gapAfter", duel.GapAfter);
        cmd.Parameters.AddWithValue("@passed", duel.Passed ? 1 : 0);
        cmd.Parameters.AddWithValue("@attackerLap", duel.AttackerLapTime);
        cmd.Parameters.AddWithValue("@defenderLap", duel.DefenderLapTime);
        cmd.Parameters.AddWithValue("@pit", duel.Pit ? 1 : 0);
        cmd.Parameters.AddWithValue("@invalid", duel.Invalid ? 1 : 0);
        cmd.Parameters.AddWithValue("@aggression", Skill(duel.AttackerSkills, "aggression"));
        cmd.Parameters.AddWithValue("@attackerSkill", Skill(duel.AttackerSkills, "race_skill"));
        cmd.Parameters.AddWithValue("@defending", Skill(duel.DefenderSkills, "defending"));
        cmd.Parameters.AddWithValue("@defenderSkill", Skill(duel.DefenderSkills, "race_skill"));
        cmd.Parameters.AddWithValue("@attackerFile", (object?)duel.AttackerFile ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@defenderFile", (object?)duel.DefenderFile ?? DBNull.Value);
        cmd.Parameters.AddWithValue("@attackerSkills", Json(duel.AttackerSkills));
        cmd.Parameters.AddWithValue("@defenderSkills", Json(duel.DefenderSkills));
        cmd.ExecuteNonQuery();
    }
}
