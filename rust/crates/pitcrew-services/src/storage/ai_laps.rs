//! Port of `LocalTelemetryStore.AiLaps.cs`: the laps and duels of the AI cars, as `AiLapLog` saw them.
//!
//! The skills of a car are a sorted map in the Rust core and a dictionary in the order of the AI file in the C#, so
//! the JSON in the `skills` columns has the same pairs in another order.

use super::dotnet::{exec, p, DateTime, StoreResult};
use super::local_telemetry_store::{add_missing_columns, LocalTelemetryStore};
use super::schema::{crlf, AI_LAP_SCHEMA};
use pitcrew_core::championship::ai_lap_log::{AiDuelRecord, AiLapRecord};
use pitcrew_core::championship::json as dotnet_json;
use rusqlite::Connection;

pub(crate) fn ensure_ai_lap_tables(conn: &Connection) -> StoreResult<()> {
    let schema = crlf(AI_LAP_SCHEMA);
    add_missing_columns(conn, &schema)?;
    conn.execute_batch(&schema)?;
    Ok(())
}

impl LocalTelemetryStore {
    pub fn save_ai_lap(&self, lap: &AiLapRecord) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        let skill = |xml: &str| -> Option<f32> { lap.skills.as_ref().and_then(|skills| skills.get(xml)).copied() };
        exec(
            conn,
            "
            INSERT INTO ai_laps (session_id, recorded_at, session_type, track_name, track_variation, car_class, car_name,
                driver_name, is_player, lap, lap_time, invalid, pit_lap, seen_whole, traffic, position, rain_density,
                ambient_temp, track_temp, ai_file, ai_file_written_at, ai_ambiguous, race_skill, qualifying_skill,
                consistency, avoidance_of_mistakes, skills)
            VALUES (@session, @at, @type, @track, @variation, @class, @car, @driver, @player, @lap, @time, @invalid, @pit,
                @whole, @traffic, @position, @rain, @ambient, @trackTemp, @file, @fileAt, @ambiguous, @race, @quali,
                @consistency, @mistakes, @skills)",
            &p! {
                "@session" => if lap.session_id > 0 { Some(lap.session_id) } else { None },
                "@at" => DateTime::from_unix_seconds(lap.at_utc).to_o(),
                "@type" => &lap.session_type,
                "@track" => &lap.track,
                "@variation" => &lap.track_variation,
                "@class" => &lap.car_class,
                "@car" => &lap.car_name,
                "@driver" => &lap.driver_name,
                "@player" => i32::from(lap.is_player),
                "@lap" => lap.lap,
                "@time" => lap.lap_time,
                "@invalid" => i32::from(lap.invalid),
                "@pit" => i32::from(lap.pit_lap),
                "@whole" => i32::from(lap.seen_whole),
                "@traffic" => lap.traffic,
                "@position" => lap.position,
                "@rain" => lap.rain_density,
                "@ambient" => lap.ambient_temp,
                "@trackTemp" => lap.track_temp,
                "@file" => lap.ai_file.as_ref(),
                "@fileAt" => lap.ai_file_written_utc.map(|at| DateTime::from_unix_seconds(at).to_o()),
                "@ambiguous" => i32::from(lap.ai_ambiguous),
                "@race" => skill("race_skill"),
                "@quali" => skill("qualifying_skill"),
                "@consistency" => skill("consistency"),
                "@mistakes" => skill("avoidance_of_mistakes"),
                "@skills" => lap.skills.as_ref().map(|skills| dotnet_json::to_string(&**skills)),
            },
        )?;
        Ok(())
    }

    pub fn save_ai_duel(&self, duel: &AiDuelRecord) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        let attacker = |xml: &str| -> Option<f32> { duel.attacker_skills.as_ref().and_then(|s| s.get(xml)).copied() };
        let defender = |xml: &str| -> Option<f32> { duel.defender_skills.as_ref().and_then(|s| s.get(xml)).copied() };
        exec(
            conn,
            "
            INSERT INTO ai_duels (session_id, recorded_at, track_name, track_variation, car_class, lap, attacker, defender,
                attacker_is_player, defender_is_player, gap_before, gap_after, passed, attacker_lap, defender_lap, pit, invalid,
                attacker_aggression, attacker_race_skill, defender_defending, defender_race_skill, attacker_file, defender_file,
                attacker_skills, defender_skills)
            VALUES (@session, @at, @track, @variation, @class, @lap, @attacker, @defender, @attackerPlayer, @defenderPlayer,
                @gapBefore, @gapAfter, @passed, @attackerLap, @defenderLap, @pit, @invalid, @aggression, @attackerSkill,
                @defending, @defenderSkill, @attackerFile, @defenderFile, @attackerSkills, @defenderSkills)",
            &p! {
                "@session" => if duel.session_id > 0 { Some(duel.session_id) } else { None },
                "@at" => DateTime::from_unix_seconds(duel.at_utc).to_o(),
                "@track" => &duel.track,
                "@variation" => &duel.track_variation,
                "@class" => &duel.car_class,
                "@lap" => duel.lap,
                "@attacker" => &duel.attacker,
                "@defender" => &duel.defender,
                "@attackerPlayer" => i32::from(duel.attacker_is_player),
                "@defenderPlayer" => i32::from(duel.defender_is_player),
                "@gapBefore" => duel.gap_before,
                "@gapAfter" => duel.gap_after,
                "@passed" => i32::from(duel.passed()),
                "@attackerLap" => duel.attacker_lap_time,
                "@defenderLap" => duel.defender_lap_time,
                "@pit" => i32::from(duel.pit),
                "@invalid" => i32::from(duel.invalid),
                "@aggression" => attacker("aggression"),
                "@attackerSkill" => attacker("race_skill"),
                "@defending" => defender("defending"),
                "@defenderSkill" => defender("race_skill"),
                "@attackerFile" => duel.attacker_file.as_ref(),
                "@defenderFile" => duel.defender_file.as_ref(),
                "@attackerSkills" => duel.attacker_skills.as_ref().map(|skills| dotnet_json::to_string(&**skills)),
                "@defenderSkills" => duel.defender_skills.as_ref().map(|skills| dotnet_json::to_string(&**skills)),
            },
        )?;
        Ok(())
    }
}
