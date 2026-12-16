//! Port of `LocalTelemetryStore.Modes.cs`.
//!
//! The destruction and rally modes locally (0.8.3): runs and stages are kept here, so that a next stage on the same
//! spot can be driven against your best time and your best destruction score per level is known. Since 0.8.4 they
//! also go to the server, for the leaderboards (POST /api/destruction/runs and /api/rally/stages): external_ref is a
//! GUID, synced says whether it has been sent (as with drift_runs).

use super::dotnet::{convert_to_f64, exec, math_round, new_guid_n, p, query, query_first, scalar, DateTime, SdsRow, StoreResult};
use super::local_telemetry_store::{add_missing_columns, LocalTelemetryStore};
use super::schema::{crlf, MODE_SCHEMA};
use pitcrew_core::championship::json as dotnet_json;
use rusqlite::Connection;
use serde_json::{json, Value as Json};

pub(crate) fn ensure_mode_tables(conn: &Connection) -> StoreResult<()> {
    let schema = crlf(MODE_SCHEMA);
    add_missing_columns(conn, &schema)?;
    conn.execute_batch(&schema)?;
    // 0.8.4: to the server for the leaderboards. Runs from before get a ref of their own here and go along too.
    for table in ["destruction_runs", "rally_stages"] {
        exec(conn, &format!("UPDATE {table} SET external_ref = lower(hex(randomblob(16))) WHERE external_ref IS NULL"), &[])?;
    }
    Ok(())
}

/// `JsonSerializer.Deserialize<float[]>(text) ?? []`, an empty list when the text is no JSON for it.
fn read_splits(text: &str) -> Vec<f32> {
    dotnet_json::from_str::<Option<Vec<f32>>>(text).ok().flatten().unwrap_or_default()
}

fn parse_utc(value: &str) -> DateTime {
    DateTime::try_parse(value).unwrap_or_else(DateTime::utc_now)
}

impl LocalTelemetryStore {
    pub fn save_destruction_run(&self, run: &DestructionRunRecord) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        exec(
            conn,
            "
            INSERT INTO destruction_runs (session_id, game_name, track_name, car_name, destruction_points,
                style_points, best_combo_points, tricks, jumps, flips, rolls, parts_lost, crushes, rollovers,
                longest_air, highest_air, max_destruction, duration_seconds, started_at, damage_dealt, cars_wrecked,
                external_ref)
            VALUES (@session, @game, @track, @car, @destruction, @style, @combo, @tricks, @jumps, @flips, @rolls,
                @parts, @crushes, @rollovers, @longestAir, @highestAir, @maxDestruction, @duration, @startedAt,
                @dealt, @wrecked, @ref)",
            &p! {
                "@ref" => &run.external_ref,
                "@session" => if run.session_id > 0 { Some(run.session_id) } else { None },
                "@game" => &run.game_name,
                "@track" => &run.track_name,
                "@car" => &run.car_name,
                "@destruction" => run.destruction_points,
                "@style" => run.style_points,
                "@combo" => run.best_combo_points,
                "@tricks" => run.tricks,
                "@jumps" => run.jumps,
                "@flips" => run.flips,
                "@rolls" => run.rolls,
                "@parts" => run.parts_lost,
                "@crushes" => run.crushes,
                "@rollovers" => run.rollovers,
                "@longestAir" => run.longest_air,
                "@highestAir" => run.highest_air,
                "@maxDestruction" => run.max_destruction,
                "@duration" => run.duration_seconds,
                "@startedAt" => run.started_at_utc.to_o(),
                "@dealt" => run.damage_dealt,
                "@wrecked" => run.cars_wrecked,
            },
        )?;
        Ok(())
    }

    /// The best total (wrecking + style) of earlier destruction runs on this level.
    pub fn get_best_destruction_total(&self, track_name: &str, game_name: &str) -> StoreResult<f64> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(0.0) };
        convert_to_f64(scalar(
            conn,
            "SELECT COALESCE(MAX(destruction_points + style_points), 0) FROM destruction_runs \
             WHERE track_name = @track AND game_name = @game",
            &p! { "@track" => track_name, "@game" => game_name },
        )?)
    }

    pub fn save_rally_stage(&self, stage: &RallyStageRecord) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        exec(
            conn,
            "
            INSERT INTO rally_stages (session_id, game_name, track_name, car_name, stage_time, distance, stage_length,
                avg_speed_kmh, top_speed_kmh, hits, worst_condition, game_timed, splits, started_at, external_ref)
            VALUES (@session, @game, @track, @car, @time, @distance, @length, @avg, @top, @hits, @condition,
                @gameTimed, @splits, @startedAt, @ref)",
            &p! {
                "@ref" => &stage.external_ref,
                "@session" => if stage.session_id > 0 { Some(stage.session_id) } else { None },
                "@game" => &stage.game_name,
                "@track" => &stage.track_name,
                "@car" => &stage.car_name,
                "@time" => stage.stage_time,
                "@distance" => stage.distance,
                "@length" => if stage.stage_length.is_nan() { None } else { Some(stage.stage_length) },
                "@avg" => stage.average_speed_kmh,
                "@top" => stage.top_speed_kmh,
                "@hits" => stage.hits,
                "@condition" => stage.worst_condition,
                "@gameTimed" => i32::from(stage.game_timed),
                "@splits" => dotnet_json::to_string(&stage.splits),
                "@startedAt" => stage.started_at_utc.to_o(),
            },
        )?;
        Ok(())
    }

    /// Destruction runs that are not on the server yet.
    pub fn get_unsynced_destruction_runs(&self) -> StoreResult<Vec<DestructionRunRecord>> {
        let mut runs = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(runs) };
        query(
            conn,
            "
            SELECT external_ref, COALESCE(game_name, ''), COALESCE(track_name, ''), COALESCE(car_name, ''),
                   destruction_points, style_points, best_combo_points, tricks, jumps, flips, rolls, parts_lost, crushes,
                   rollovers, longest_air, highest_air, max_destruction, duration_seconds, started_at, damage_dealt,
                   cars_wrecked
            FROM destruction_runs WHERE synced = 0 AND external_ref IS NOT NULL ORDER BY id",
            &[],
            |r| {
                runs.push(DestructionRunRecord {
                    external_ref: r.string(0)?,
                    game_name: r.string(1)?,
                    track_name: r.string(2)?,
                    car_name: r.string(3)?,
                    destruction_points: r.double(4)?,
                    style_points: r.double(5)?,
                    best_combo_points: r.double(6)?,
                    tricks: r.int32(7)?,
                    jumps: r.int32(8)?,
                    flips: r.int32(9)?,
                    rolls: r.int32(10)?,
                    parts_lost: r.int32(11)?,
                    crushes: r.int32(12)?,
                    rollovers: r.int32(13)?,
                    longest_air: r.double(14)?,
                    highest_air: r.double(15)?,
                    max_destruction: r.double(16)?,
                    duration_seconds: r.double(17)?,
                    started_at_utc: parse_utc(&r.string(18)?),
                    damage_dealt: r.double(19)?,
                    cars_wrecked: r.int32(20)?,
                    session_id: 0,
                });
                Ok(())
            },
        )?;
        Ok(runs)
    }

    /// Rally stages that are not on the server yet.
    pub fn get_unsynced_rally_stages(&self) -> StoreResult<Vec<RallyStageRecord>> {
        let mut stages = Vec::new();
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(stages) };
        query(
            conn,
            "
            SELECT external_ref, COALESCE(game_name, ''), COALESCE(track_name, ''), COALESCE(car_name, ''), stage_time,
                   distance, stage_length, avg_speed_kmh, top_speed_kmh, hits, worst_condition, game_timed, splits, started_at
            FROM rally_stages WHERE synced = 0 AND external_ref IS NOT NULL ORDER BY id",
            &[],
            |r| {
                let splits = read_splits(&r.string(12)?);
                stages.push(RallyStageRecord {
                    external_ref: r.string(0)?,
                    game_name: r.string(1)?,
                    track_name: r.string(2)?,
                    car_name: r.string(3)?,
                    stage_time: r.double(4)?,
                    distance: r.double(5)?,
                    stage_length: if r.is_null(6)? { f64::NAN } else { r.double(6)? },
                    average_speed_kmh: r.double(7)?,
                    top_speed_kmh: r.double(8)?,
                    hits: r.int32(9)?,
                    worst_condition: r.int32(10)?,
                    game_timed: r.int32(11)? != 0,
                    splits,
                    started_at_utc: parse_utc(&r.string(13)?),
                    session_id: 0,
                });
                Ok(())
            },
        )?;
        Ok(stages)
    }

    pub fn mark_destruction_run_synced(&self, external_ref: &str) -> StoreResult<()> {
        self.mark_mode_synced("destruction_runs", external_ref)
    }

    pub fn mark_rally_stage_synced(&self, external_ref: &str) -> StoreResult<()> {
        self.mark_mode_synced("rally_stages", external_ref)
    }

    fn mark_mode_synced(&self, table: &str, external_ref: &str) -> StoreResult<()> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(()) };
        exec(conn, &format!("UPDATE {table} SET synced = 1 WHERE external_ref = @ref"), &p! { "@ref" => external_ref })?;
        Ok(())
    }

    /// The fastest earlier stage on this spot (game + stage), with split times; `None` when there is none yet.
    /// Only stages the game timed itself or that were as long: self-timed BeamNG drives of another length are no
    /// comparison.
    pub fn get_best_rally_stage(&self, game_name: &str, track_name: &str) -> StoreResult<Option<RallyStageRecord>> {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return Ok(None) };
        query_first(
            conn,
            "
            SELECT stage_time, distance, stage_length, splits FROM rally_stages
            WHERE game_name = @game AND track_name = @track AND game_timed = 1
            ORDER BY stage_time ASC LIMIT 1",
            &p! { "@game" => game_name, "@track" => track_name },
            |r| {
                let splits = read_splits(&r.string(3)?);
                Ok(RallyStageRecord {
                    game_name: game_name.to_string(),
                    track_name: track_name.to_string(),
                    stage_time: r.double(0)?,
                    distance: r.double(1)?,
                    stage_length: if r.is_null(2)? { f64::NAN } else { r.double(2)? },
                    splits,
                    game_timed: true,
                    ..RallyStageRecord::default()
                })
            },
        )
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct DestructionRunRecord {
    /// Unique per run: the server updates a second upload with it instead of counting it twice.
    pub external_ref: String,
    pub session_id: i32,
    pub game_name: String,
    pub track_name: String,
    pub car_name: String,
    pub destruction_points: f64,
    pub style_points: f64,
    pub best_combo_points: f64,
    pub tricks: i32,
    pub jumps: i32,
    pub flips: i32,
    pub rolls: i32,
    pub parts_lost: i32,
    pub crushes: i32,
    /// Damage other cars took from you (BeamNG unit, PCB6).
    pub damage_dealt: f64,
    pub cars_wrecked: i32,
    pub rollovers: i32,
    pub longest_air: f64,
    pub highest_air: f64,
    pub max_destruction: f64,
    pub duration_seconds: f64,
    pub started_at_utc: DateTime,
}

impl Default for DestructionRunRecord {
    fn default() -> Self {
        DestructionRunRecord {
            external_ref: new_guid_n(),
            session_id: 0,
            game_name: String::new(),
            track_name: String::new(),
            car_name: String::new(),
            destruction_points: 0.0,
            style_points: 0.0,
            best_combo_points: 0.0,
            tricks: 0,
            jumps: 0,
            flips: 0,
            rolls: 0,
            parts_lost: 0,
            crushes: 0,
            damage_dealt: 0.0,
            cars_wrecked: 0,
            rollovers: 0,
            longest_air: 0.0,
            highest_air: 0.0,
            max_destruction: 0.0,
            duration_seconds: 0.0,
            started_at_utc: DateTime::utc_now(),
        }
    }
}

impl DestructionRunRecord {
    /// The shape POST /api/destruction/runs expects.
    pub fn to_upload_payload(&self) -> Json {
        json!({
            "external_ref": self.external_ref,
            "game_name": self.game_name,
            "track_name": self.track_name,
            "car_name": self.car_name,
            "destruction_points": math_round(self.destruction_points, 0),
            "style_points": math_round(self.style_points, 0),
            "best_combo_points": math_round(self.best_combo_points, 0),
            "tricks": self.tricks, "jumps": self.jumps, "flips": self.flips, "rolls": self.rolls,
            "parts_lost": self.parts_lost, "crushes": self.crushes, "rollovers": self.rollovers,
            "damage_dealt": math_round(self.damage_dealt, 0),
            "cars_wrecked": self.cars_wrecked,
            "longest_air": math_round(self.longest_air, 2),
            "highest_air": math_round(self.highest_air, 2),
            "max_destruction": math_round(self.max_destruction, 3),
            "duration_seconds": math_round(self.duration_seconds, 1),
            "started_at": self.started_at_utc.to_o(),
        })
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct RallyStageRecord {
    /// Unique per stage (see [`DestructionRunRecord::external_ref`]).
    pub external_ref: String,
    pub session_id: i32,
    pub game_name: String,
    pub track_name: String,
    pub car_name: String,
    pub stage_time: f64,
    pub distance: f64,
    pub stage_length: f64,
    pub average_speed_kmh: f64,
    pub top_speed_kmh: f64,
    pub hits: i32,
    pub worst_condition: i32,
    pub game_timed: bool,
    pub splits: Vec<f32>,
    pub started_at_utc: DateTime,
}

impl Default for RallyStageRecord {
    fn default() -> Self {
        RallyStageRecord {
            external_ref: new_guid_n(),
            session_id: 0,
            game_name: String::new(),
            track_name: String::new(),
            car_name: String::new(),
            stage_time: 0.0,
            distance: 0.0,
            stage_length: f64::NAN,
            average_speed_kmh: 0.0,
            top_speed_kmh: 0.0,
            hits: 0,
            worst_condition: 0,
            game_timed: false,
            splits: Vec::new(),
            started_at_utc: DateTime::utc_now(),
        }
    }
}

impl RallyStageRecord {
    /// The shape POST /api/rally/stages expects.
    pub fn to_upload_payload(&self) -> Json {
        json!({
            "external_ref": self.external_ref,
            "game_name": self.game_name,
            "track_name": self.track_name,
            "car_name": self.car_name,
            "stage_time": math_round(self.stage_time, 3),
            "distance": math_round(self.distance, 1),
            "stage_length": if self.stage_length.is_nan() { None } else { Some(math_round(self.stage_length, 1)) },
            "avg_speed_kmh": math_round(self.average_speed_kmh, 1),
            "top_speed_kmh": math_round(self.top_speed_kmh, 1),
            "hits": self.hits,
            "game_timed": self.game_timed,
            "started_at": self.started_at_utc.to_o(),
        })
    }
}
