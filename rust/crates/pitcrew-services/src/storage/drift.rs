//! Port of `LocalTelemetryStore.Drift.cs`.
//!
//! Drift runs locally: saved here first, then sent to the server at the sync. That way a run is not lost when you
//! drive offline or are not logged in. external_ref is a GUID; the server uses it to update a second upload of the
//! same run instead of duplicating it.

use super::dotnet::{convert_to_i32, exec, math_round, new_guid_n, p, query, DateTime, SdsRow, StoreResult};
use super::local_telemetry_store::{add_missing_columns, LocalTelemetryStore};
use super::schema::{crlf, DRIFT_SCHEMA};
use rusqlite::types::Value;
use rusqlite::Connection;
use serde_json::{json, Value as Json};

pub(crate) fn ensure_drift_tables(conn: &Connection) -> StoreResult<()> {
    // Runs from before 0.8.2 do not know the bonus yet, from before 0.8.3 the damage (BeamNG): AddMissingColumns
    // adds them.
    let schema = crlf(DRIFT_SCHEMA);
    add_missing_columns(conn, &schema)?;
    conn.execute_batch(&schema)?;
    Ok(())
}

impl LocalTelemetryStore {
    pub fn save_drift_run(&self, run: &DriftRunRecord) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        exec(
            conn,
            "
            INSERT INTO drift_runs (external_ref, session_id, game_name, track_name, car_name, total_points,
                best_chain_points, chains_banked, chains_lost, transitions, spins, hits, drift_seconds,
                duration_seconds, avg_angle, max_angle, max_speed_kmh, bonus_points, near_misses,
                full_360s, tandem_seconds, closest_wall, parts_lost, crashes, damage_points, started_at, synced)
            VALUES (@ref, @session, @game, @track, @car, @total, @best, @banked, @lost, @transitions, @spins,
                @hits, @driftSeconds, @duration, @avgAngle, @maxAngle, @maxSpeed, @bonus, @nearMisses,
                @full360s, @tandemSeconds, @closestWall, @partsLost, @crashes, @damagePoints, @startedAt, 0)",
            &p! {
                "@partsLost" => run.parts_lost,
                "@crashes" => run.crashes,
                "@damagePoints" => run.damage_points,
                "@ref" => &run.external_ref,
                "@session" => if run.session_id > 0 { Some(run.session_id) } else { None },
                "@game" => &run.game_name,
                "@track" => &run.track_name,
                "@car" => &run.car_name,
                "@total" => run.total_points,
                "@best" => run.best_chain_points,
                "@banked" => run.chains_banked,
                "@lost" => run.chains_lost,
                "@transitions" => run.transitions,
                "@spins" => run.spins,
                "@hits" => run.hits,
                "@driftSeconds" => run.drift_seconds,
                "@duration" => run.duration_seconds,
                "@avgAngle" => run.average_angle,
                "@maxAngle" => run.max_angle,
                "@maxSpeed" => run.max_speed_kmh,
                "@bonus" => run.bonus_points,
                "@nearMisses" => run.near_misses,
                "@full360s" => run.full_360s,
                "@tandemSeconds" => run.tandem_seconds,
                // Nothing measured stays empty; zero would mean "touched the wall".
                "@closestWall" => if run.closest_wall.is_nan() { None } else { Some(run.closest_wall) },
                "@startedAt" => run.started_at_utc.to_o(),
            },
        )?;
        Ok(())
    }

    pub fn get_unsynced_drift_runs(&self) -> StoreResult<Vec<DriftRunRecord>> {
        let mut runs = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(runs) };
        query(
            conn,
            "
            SELECT external_ref, COALESCE(session_id, 0), COALESCE(game_name, ''), COALESCE(track_name, ''),
                   COALESCE(car_name, ''), total_points, best_chain_points, chains_banked, chains_lost,
                   transitions, spins, hits, drift_seconds, duration_seconds, avg_angle, max_angle,
                   max_speed_kmh, bonus_points, near_misses, full_360s, tandem_seconds, closest_wall,
                   started_at, parts_lost, crashes, damage_points
            FROM drift_runs WHERE synced = 0 ORDER BY id",
            &[],
            |r| {
                runs.push(DriftRunRecord {
                    external_ref: r.string(0)?,
                    session_id: convert_to_i32(Some(r.get::<_, Value>(1)?))?,
                    game_name: r.string(2)?,
                    track_name: r.string(3)?,
                    car_name: r.string(4)?,
                    total_points: r.double(5)?,
                    best_chain_points: r.double(6)?,
                    chains_banked: r.int32(7)?,
                    chains_lost: r.int32(8)?,
                    transitions: r.int32(9)?,
                    spins: r.int32(10)?,
                    hits: r.int32(11)?,
                    drift_seconds: r.double(12)?,
                    duration_seconds: r.double(13)?,
                    average_angle: r.double(14)?,
                    max_angle: r.double(15)?,
                    max_speed_kmh: r.double(16)?,
                    bonus_points: r.double(17)?,
                    near_misses: r.int32(18)?,
                    full_360s: r.int32(19)?,
                    tandem_seconds: r.double(20)?,
                    closest_wall: if r.is_null(21)? { f64::NAN } else { r.double(21)? },
                    started_at_utc: DateTime::try_parse(&r.string(22)?).unwrap_or_else(DateTime::utc_now),
                    parts_lost: r.int32(23)?,
                    crashes: r.int32(24)?,
                    damage_points: r.double(25)?,
                });
                Ok(())
            },
        )?;
        Ok(runs)
    }

    pub fn mark_drift_run_synced(&self, external_ref: &str) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        exec(conn, "UPDATE drift_runs SET synced = 1 WHERE external_ref = @ref", &p! { "@ref" => external_ref })?;
        Ok(())
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct DriftRunRecord {
    pub external_ref: String,
    pub session_id: i32,
    pub game_name: String,
    pub track_name: String,
    pub car_name: String,
    pub total_points: f64,
    pub best_chain_points: f64,
    pub chains_banked: i32,
    pub chains_lost: i32,
    pub transitions: i32,
    pub spins: i32,
    pub hits: i32,
    pub drift_seconds: f64,
    pub duration_seconds: f64,
    pub average_angle: f64,
    pub max_angle: f64,
    pub max_speed_kmh: f64,
    /// The part of the points that comes from driving close (wall and tandem).
    pub bonus_points: f64,
    pub near_misses: i32,
    /// Whole turns that ended cleanly; spins count apart.
    pub full_360s: i32,
    pub tandem_seconds: f64,
    /// The smallest measured room to a wall (m); NaN when the game does not measure.
    pub closest_wall: f64,
    /// Body parts that came off during a chain (BeamNG).
    pub parts_lost: i32,
    /// Chains that ended with a wheel out of true, off or flat.
    pub crashes: i32,
    /// The part of the bonus that comes from damage (lost parts and bodywork).
    pub damage_points: f64,
    pub started_at_utc: DateTime,
}

impl Default for DriftRunRecord {
    fn default() -> Self {
        DriftRunRecord {
            external_ref: new_guid_n(),
            session_id: 0,
            game_name: String::new(),
            track_name: String::new(),
            car_name: String::new(),
            total_points: 0.0,
            best_chain_points: 0.0,
            chains_banked: 0,
            chains_lost: 0,
            transitions: 0,
            spins: 0,
            hits: 0,
            drift_seconds: 0.0,
            duration_seconds: 0.0,
            average_angle: 0.0,
            max_angle: 0.0,
            max_speed_kmh: 0.0,
            bonus_points: 0.0,
            near_misses: 0,
            full_360s: 0,
            tandem_seconds: 0.0,
            closest_wall: f64::NAN,
            parts_lost: 0,
            crashes: 0,
            damage_points: 0.0,
            started_at_utc: DateTime::utc_now(),
        }
    }
}

impl DriftRunRecord {
    /// The shape POST /api/drift/runs expects.
    pub fn to_upload_payload(&self) -> Json {
        json!({
            "external_ref": self.external_ref,
            "game_name": self.game_name,
            "track_name": self.track_name,
            "car_name": self.car_name,
            "total_points": math_round(self.total_points, 0),
            "best_chain_points": math_round(self.best_chain_points, 0),
            "chains_banked": self.chains_banked,
            "chains_lost": self.chains_lost,
            "transitions": self.transitions,
            "spins": self.spins,
            "hits": self.hits,
            "drift_seconds": math_round(self.drift_seconds, 2),
            "duration_seconds": math_round(self.duration_seconds, 1),
            "avg_angle": math_round(self.average_angle, 1),
            "max_angle": math_round(self.max_angle, 1),
            "max_speed_kmh": math_round(self.max_speed_kmh, 1),
            "bonus_points": math_round(self.bonus_points, 0),
            "near_misses": self.near_misses,
            "full_360s": self.full_360s,
            "tandem_seconds": math_round(self.tandem_seconds, 2),
            "closest_wall": if self.closest_wall.is_nan() { None } else { Some(math_round(self.closest_wall, 2)) },
            "parts_lost": self.parts_lost,
            "crashes": self.crashes,
            "damage_points": math_round(self.damage_points, 0),
            "started_at": self.started_at_utc.to_o(),
        })
    }
}
