//! Port of `LocalTelemetryStore.Coach.cs`.
//!
//! Storage for Jack's corner coach: the corner map per track, and the telemetry of earlier sessions to take your best
//! pass per corner from.
//!
//! The map stands apart from the old track_layouts table: that one numbered corners in the order you braked and is
//! of no use to the coach any more.

use super::dotnet::{debug_line, exec, p, query, scalar, DateTime, MdsRow, StoreResult};
use super::local_telemetry_store::{add_missing_columns, LocalTelemetryStore};
use super::schema::{crlf, COACH_SCHEMA};
use pitcrew_core::coaching::session_trace::CoachSample;
use pitcrew_core::coaching::{TrackCornerMap, TrackSurface};
use rusqlite::types::Value;
use rusqlite::Connection;

pub(crate) fn ensure_coach_tables(conn: &Connection) -> StoreResult<()> {
    let schema = crlf(COACH_SCHEMA);
    add_missing_columns(conn, &schema)?;
    conn.execute_batch(&schema)?;
    Ok(())
}

impl LocalTelemetryStore {
    pub fn load_coach_track_map(&self, game: &str, track: &str, variation: &str) -> Option<TrackCornerMap> {
        let read = (|| -> StoreResult<Option<TrackCornerMap>> {
            let conn = self.create_read_connection()?;
            let json = match scalar(
                &conn,
                "SELECT map_json FROM coach_track_maps WHERE game = $g AND track = $t AND variation = $v",
                &p! { "$g" => game, "$t" => track, "$v" => variation },
            )? {
                Some(Value::Text(text)) => Some(text),
                _ => None,
            };
            let mut map = json.and_then(|json| TrackCornerMap::from_json(&json));
            if let Some(map) = map.as_mut() {
                map.apply_official_numbers(track, variation); // the circuit's own corner numbers, as Jack says them
            }
            Ok(map)
        })();
        match read {
            Ok(map) => map,
            Err(e) => {
                debug_line(&format!("[LocalStore] LoadCoachTrackMap: {e}"));
                None
            }
        }
    }

    /// A corner map of the same circuit under another layout name with the same length (AMS2's Monza_2020 and
    /// Monza_2005 are one layout), or `None`. With the circuit's own corner numbers, as `load_coach_track_map`.
    pub fn load_coach_track_map_same_length(
        &self,
        game: &str,
        track: &str,
        variation: &str,
        length: f32,
    ) -> Option<TrackCornerMap> {
        if length < 500.0 {
            return None;
        }
        let read = (|| -> StoreResult<Option<TrackCornerMap>> {
            let conn = self.create_read_connection()?;
            let mut found = None;
            query(
                &conn,
                "SELECT map_json FROM coach_track_maps WHERE game = $g AND track = $t",
                &p! { "$g" => game, "$t" => track },
                |r| {
                    if found.is_some() || r.m_is_null(0)? {
                        return Ok(());
                    }
                    let Some(mut map) = TrackCornerMap::from_json(&r.m_string(0)?) else { return Ok(()) };
                    if (map.track_length - length).abs() > length * 0.01 {
                        return Ok(());
                    }
                    map.apply_official_numbers(track, variation);
                    found = Some(map);
                    Ok(())
                },
            )?;
            Ok(found)
        })();
        match read {
            Ok(map) => map,
            Err(e) => {
                debug_line(&format!("[LocalStore] LoadCoachTrackMapSameLength: {e}"));
                None
            }
        }
    }

    /// Only from the UI thread: writes through the ordinary connection.
    pub fn save_coach_track_map(&self, game: &str, track: &str, variation: &str, map: &TrackCornerMap) {
        let g = self.lock();
        let Some(conn) = g.conn.as_ref() else { return };
        let saved = exec(
            conn,
            "
                INSERT OR REPLACE INTO coach_track_maps (game, track, variation, map_json, updated_at)
                VALUES (@g, @t, @v, @j, @u)",
            &p! {
                "@g" => game,
                "@t" => track,
                "@v" => variation,
                "@j" => map.to_json(),
                "@u" => DateTime::utc_now().to_o(),
            },
        );
        if let Err(e) = saved {
            debug_line(&format!("[LocalStore] SaveCoachTrackMap: {e}"));
        }
    }

    /// Earlier sessions on this track, newest first. With `car` only that car (for the best passes), without every
    /// car (to build a map: the corners are in the same place for every car).
    ///
    /// `wet`: only sessions with rain (true) or without (false); `None`: any. A wet lap is no reference for a dry
    /// one or the other way round (9 Oct 2026, Hockenheim in the rain: "you're five km/h over your best" against dry
    /// runs).
    #[allow(clippy::too_many_arguments)]
    pub fn get_coach_history_sessions(
        &self,
        game: &str,
        track: &str,
        variation: &str,
        car: Option<&str>,
        exclude_session_id: i32,
        limit: i32,
        wet: Option<bool>,
    ) -> Vec<i32> {
        let mut ids = Vec::new();
        let read = (|| -> StoreResult<()> {
            let conn = self.create_read_connection()?;
            query(
                &conn,
                "
                SELECT s.id FROM sessions s
                WHERE s.track = $t AND IFNULL(s.track_variation, '') = $v AND IFNULL(s.game_name, '') = $g
                  AND ($c IS NULL OR s.car = $c) AND s.id != $x
                  AND EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.valid = 1)
                  AND ($w IS NULL OR $w = EXISTS (SELECT 1 FROM telemetry tw WHERE tw.session_id = s.id AND tw.rain_density > 0.05))
                ORDER BY s.id DESC LIMIT $n",
                &p! {
                    "$w" => wet.map(i32::from),
                    "$t" => track,
                    "$v" => variation,
                    "$g" => game,
                    "$c" => car,
                    "$x" => exclude_session_id,
                    "$n" => limit,
                },
                |r| {
                    ids.push(r.m_int32(0)?);
                    Ok(())
                },
            )
        })();
        if let Err(e) = read {
            debug_line(&format!("[LocalStore] GetCoachHistorySessions: {e}"));
        }
        ids
    }

    /// The telemetry of a session in order, as moments of measurement for the coach.
    /// Reads through a read-only connection of its own: can run in the background.
    pub fn read_coach_samples(&self, session_id: i32) -> Vec<CoachSample> {
        let mut samples = Vec::new();
        let read = (|| -> StoreResult<()> {
            let conn = self.create_read_connection()?;
            let mut terrain = [0u32; 4];
            query(
                &conn,
                "
                SELECT IFNULL(lap_distance, -1), IFNULL(lap_time, -1), IFNULL(speed, 0),
                       IFNULL(throttle, 0), IFNULL(brake, 0), IFNULL(steering, 0), IFNULL(gear, 0),
                       IFNULL(world_pos_x, 0), IFNULL(world_pos_z, 0),
                       IFNULL(lap_invalidated, 0), IFNULL(pit_mode, 0),
                       IFNULL(terrain_fl, 0), IFNULL(terrain_fr, 0), IFNULL(terrain_rl, 0), IFNULL(terrain_rr, 0),
                       local_accel_x, local_accel_z, local_accel_y
                FROM telemetry WHERE session_id = $id ORDER BY id",
                &p! { "$id" => session_id },
                |r| {
                    // What the wheels were on (AMS2): a pass over the grass or across the run-off is no best to
                    // coach towards.
                    for (i, code) in terrain.iter_mut().enumerate() {
                        *code = r.m_int32(11 + i)?.max(0) as u32;
                    }
                    let accel = |i: usize| -> StoreResult<f32> {
                        if r.m_is_null(i)? {
                            Ok(f32::NAN)
                        } else {
                            Ok(r.m_double(i)? as f32)
                        }
                    };
                    samples.push(CoachSample {
                        lap_distance: r.m_double(0)? as f32,
                        lap_time: r.m_double(1)? as f32,
                        speed: r.m_double(2)? as f32,
                        throttle: r.m_double(3)? as f32,
                        brake: r.m_double(4)? as f32,
                        steering: r.m_double(5)? as f32,
                        gear: r.m_int32(6)?,
                        x: r.m_double(7)? as f32,
                        z: r.m_double(8)? as f32,
                        lap_invalidated: r.m_int32(9)? != 0,
                        in_pit: r.m_int32(10)? != 0,
                        traffic: false,
                        off_track: TrackSurface::is_off(&terrain),
                        wide: TrackSurface::is_wide(&terrain),
                        yellow: false,
                        traffic_ahead: false,
                        lat_accel: accel(15)?,
                        lon_accel: accel(16)?,
                        vert_accel: accel(17)?,
                    });
                    Ok(())
                },
            )
        })();
        if let Err(e) = read {
            debug_line(&format!("[LocalStore] ReadCoachSamples({session_id}): {e}"));
        }
        samples
    }
}
