//! Port of `LocalTelemetryStore.Carlo.cs`.
//!
//! What Carlo knows from earlier sessions: consumption per lap, lap time and tyre wear on this track with this car.
//! With that he has a plan before the start of a race, also without practice beforehand.
//!
//! Per lap: the fuel at the start of the lap minus that at the start of the next. Laps in which the car was in the
//! pits do not count (it was refuelled then, or uses next to nothing). The median, so that a lap behind the safety
//! car or a spin does not move the number.

use super::dotnet::{debug_line, p, query, MdsRow, StoreResult};
use super::local_telemetry_store::LocalTelemetryStore;
use pitcrew_core::models::tyre_wear_scale;

/// What `LoadCarloHistory` gives: the C# `EngineerHistory` (Strategy/RaceEngineer.cs), which is not in the Rust core
/// yet. Its `Source` is a localized text ("ui.carlo.src.history_laps" with the number of laps); the localization is
/// not ported either, so here it is that key and the number.
#[derive(Debug, Clone, PartialEq)]
pub struct CarloHistory {
    pub litres_per_lap: f32,
    pub avg_lap_time: f32,
    pub best_lap_time: f32,
    pub tyre_wear_per_lap: f32,
    /// The key of the text of `EngineerHistory.Source`.
    pub source_key: &'static str,
    /// What goes in that text: the laps the consumption was measured over.
    pub source_laps: i32,
}

fn median(values: &[f32]) -> f32 {
    let mut sorted = values.to_vec();
    // `OrderBy` is a stable sort with the default comparer (NaN first)
    sorted.sort_by(|a, b| a.partial_cmp(b).unwrap_or_else(|| b.is_nan().cmp(&a.is_nan())));
    sorted[sorted.len() / 2]
}

impl LocalTelemetryStore {
    pub fn load_carlo_history(&self, game: &str, track: &str, car: &str, exclude_session_id: i32) -> Option<CarloHistory> {
        let read = (|| -> StoreResult<Option<CarloHistory>> {
            let conn = self.create_read_connection()?;

            let mut ids: Vec<(i32, f32)> = Vec::new();
            query(
                &conn,
                "
                    SELECT id, IFNULL(setup_fuel_capacity, 0) FROM sessions
                    WHERE IFNULL(game_name, '') = $g AND track = $t AND car = $c AND id != $x
                      AND IFNULL(setup_fuel_capacity, 0) > 0
                    ORDER BY id DESC LIMIT 6",
                &p! { "$g" => game, "$t" => track, "$c" => car, "$x" => exclude_session_id },
                |r| {
                    ids.push((r.m_int32(0)?, r.m_double(1)? as f32));
                    Ok(())
                },
            )?;
            if ids.is_empty() {
                return Ok(None);
            }

            let mut fuel_per_lap: Vec<f32> = Vec::new();
            let mut wear_per_lap: Vec<f32> = Vec::new();
            let mut lap_times: Vec<f32> = Vec::new();
            for (id, capacity) in ids {
                // Per lap: the first moment of measurement, and whether the car was in the pits that lap.
                let mut laps: Vec<(i32, f32, f32, bool)> = Vec::new();
                query(
                    &conn,
                    "
                        SELECT t.lap, t.fuel_level, f.pit,
                               IFNULL(t.tyre_wear_fl, 0), IFNULL(t.tyre_wear_fr, 0), IFNULL(t.tyre_wear_rl, 0), IFNULL(t.tyre_wear_rr, 0)
                        FROM telemetry t
                        JOIN (SELECT lap, MIN(id) AS first_id, MAX(IFNULL(pit_mode, 0)) AS pit
                              FROM telemetry WHERE session_id = $s GROUP BY lap) f ON f.first_id = t.id
                        ORDER BY t.lap",
                    &p! { "$s" => id },
                    |r| {
                        // The most worn tyre. Older AC recordings hold the grip left (100 = new): MAX of those raw
                        // values picked the least worn one (TyreWearScale).
                        let mut worst = 0f32;
                        for c in 3..=6 {
                            worst = worst.max(tyre_wear_scale::to_worn_fraction(r.m_double(c)? as f32));
                        }
                        laps.push((
                            r.m_int32(0)?,
                            if r.m_is_null(1)? { 0.0 } else { r.m_double(1)? as f32 },
                            worst,
                            !r.m_is_null(2)? && r.m_int64(2)? != 0,
                        ));
                        Ok(())
                    },
                )?;

                for i in 0..laps.len().saturating_sub(1) {
                    let (lap, fuel, wear, pit) = laps[i];
                    let next = laps[i + 1];
                    // The first lap (out of the box or the start) does not count, as in the app.
                    if lap < 1 || pit || next.0 != lap + 1 {
                        continue;
                    }
                    let used = (fuel - next.1) * capacity;
                    if used > 0.05 && used < 20.0 {
                        fuel_per_lap.push(used);
                    }
                    let worn = next.2 - wear;
                    if worn > 0.00005 && worn < 0.2 {
                        wear_per_lap.push(worn);
                    }
                }

                query(
                    &conn,
                    "SELECT lap_time FROM lap_times WHERE session_id = $s AND valid = 1 AND lap_time > 20",
                    &p! { "$s" => id },
                    |r| {
                        lap_times.push(r.m_double(0)? as f32);
                        Ok(())
                    },
                )?;
            }

            if fuel_per_lap.len() < 3 {
                return Ok(None);
            }
            Ok(Some(CarloHistory {
                litres_per_lap: median(&fuel_per_lap),
                avg_lap_time: if lap_times.is_empty() { 0.0 } else { median(&lap_times) },
                best_lap_time: if lap_times.is_empty() {
                    0.0
                } else {
                    lap_times.iter().copied().fold(f32::INFINITY, f32::min)
                },
                tyre_wear_per_lap: if wear_per_lap.len() >= 3 { median(&wear_per_lap) } else { 0.0 },
                source_key: "ui.carlo.src.history_laps",
                source_laps: fuel_per_lap.len() as i32,
            }))
        })();
        match read {
            Ok(history) => history,
            Err(e) => {
                debug_line(&format!("[LocalStore] LoadCarloHistory: {e}"));
                None
            }
        }
    }
}
