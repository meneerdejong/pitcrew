//! Port of `LocalBenchmarkEngine.cs`: personal benchmarks from the local database, and the community's from the
//! server when there is one.
//!
//! The C# fetches the three community benchmarks at the same time (`Task.WhenAll`); here they are asked one after
//! the other (the server client of this crate blocks). What the server answered is read by
//! [`parse_community_benchmark`], [`parse_community_corner_benchmarks`] and [`parse_community_setup_benchmark`], which
//! need no server.

use crate::api::PitCrewApiClient;
use crate::storage::dotnet::{convert_to_i32, p, query, scalar, MdsRow, StoreResult};
use crate::storage::LocalTelemetryStore;
use rusqlite::Row;
use serde_json::Value;

const MIN_LAPS_FOR_BENCHMARK: usize = 5;
const MIN_PASSES_FOR_CORNER: i32 = 3;

/// Local benchmark engine. Calculates personal benchmarks from local SQLite data. Fetches community benchmarks from
/// server when available.
pub struct LocalBenchmarkEngine<'a> {
    store: &'a LocalTelemetryStore,
    api_client: Option<&'a PitCrewApiClient>,
}

impl<'a> LocalBenchmarkEngine<'a> {
    pub fn new(store: &'a LocalTelemetryStore, api_client: Option<&'a PitCrewApiClient>) -> Self {
        LocalBenchmarkEngine { store, api_client }
    }

    /// Set or update the API client for community benchmarks.
    pub fn set_api_client(&mut self, client: Option<&'a PitCrewApiClient>) {
        self.api_client = client;
    }

    /// Combined personal + community benchmarks.
    pub fn get_merged_benchmark(&self, track: &str, car: &str, game_name: &str) -> MergedBenchmark {
        // Personal benchmarks (always available offline)
        let mut result = MergedBenchmark {
            personal: self.calculate_personal_benchmark(track, car, game_name).ok().flatten(),
            personal_corners: self.calculate_personal_corner_benchmarks(track, car, game_name).ok().flatten(),
            ..MergedBenchmark::default()
        };

        // Community benchmarks (server-dependent)
        if self.api_client.is_some() {
            result.community = self.fetch_community_benchmark(track, car, game_name);
            result.community_corners = self.fetch_community_corner_benchmarks(track, car, game_name);
            result.community_setup = self.fetch_community_setup_benchmark(track, car, game_name, "dry");

            // Calculate player percentile if we have both personal best and community data
            if let (Some(personal), Some(community)) = (&result.personal, &mut result.community) {
                if personal.best_lap > 0.0 {
                    community.player_percentile = calculate_percentile(personal.best_lap, community);
                }
            }
        }

        result
    }

    /// Calculate personal benchmark from own historical lap times on same track+car+game.
    pub fn calculate_personal_benchmark(&self, track: &str, car: &str, game_name: &str) -> StoreResult<Option<PersonalBenchmark>> {
        let conn = self.store.create_read_connection()?;

        let mut times: Vec<f32> = Vec::new();
        query(
            &conn,
            "
            SELECT lt.lap_time FROM lap_times lt
            JOIN sessions s ON lt.session_id = s.id
            WHERE s.track = @track AND s.car = @car
            AND (@game = '' OR s.game_name = @game)
            AND lt.valid = 1 AND lt.lap_time > 0
            ORDER BY lt.lap_time",
            &p! { "@track" => track, "@car" => car, "@game" => game_name },
            |r| {
                times.push(r.m_float(0)?);
                Ok(())
            },
        )?;

        if times.len() < MIN_LAPS_FOR_BENCHMARK {
            return Ok(None);
        }

        // Count sessions
        let sessions = convert_to_i32(scalar(
            &conn,
            "
            SELECT COUNT(DISTINCT s.id) FROM sessions s
            JOIN lap_times lt ON lt.session_id = s.id
            WHERE s.track = @track AND s.car = @car
            AND (@game = '' OR s.game_name = @game)
            AND lt.valid = 1 AND lt.lap_time > 0",
            &p! { "@track" => track, "@car" => car, "@game" => game_name },
        )?)?;

        Ok(Some(PersonalBenchmark {
            best_lap: times[0],
            avg_lap: super::text::average(times.iter().copied()).unwrap_or(0.0),
            median_lap: percentile(&times, 0.50),
            p10_lap: percentile(&times, 0.10),
            p25_lap: percentile(&times, 0.25),
            p75_lap: percentile(&times, 0.75),
            p90_lap: percentile(&times, 0.90),
            std_dev: std_dev(&times),
            total_sessions: sessions,
            total_valid_laps: times.len() as i32,
        }))
    }

    /// Calculate personal corner benchmarks from own corner_passes data.
    pub fn calculate_personal_corner_benchmarks(
        &self,
        track: &str,
        car: &str,
        game_name: &str,
    ) -> StoreResult<Option<Vec<PersonalCornerBenchmark>>> {
        let conn = self.store.create_read_connection()?;

        let mut corners = Vec::new();
        query(
            &conn,
            "
            SELECT cp.corner_number,
                   COUNT(*) as passes,
                   AVG(cp.entry_speed) * 3.6, MIN(cp.entry_speed) * 3.6,
                   AVG(cp.min_speed) * 3.6, MIN(cp.min_speed) * 3.6,
                   AVG(cp.exit_speed) * 3.6, MAX(cp.exit_speed) * 3.6,
                   AVG(cp.brake_point_distance), MIN(cp.brake_point_distance),
                   AVG(cp.trail_braking) * 100
            FROM corner_passes cp
            JOIN sessions s ON cp.session_id = s.id
            WHERE s.track = @track AND s.car = @car
            AND (@game = '' OR s.game_name = @game)
            GROUP BY cp.corner_number
            HAVING COUNT(*) >= @minPasses
            ORDER BY cp.corner_number",
            &p! { "@track" => track, "@car" => car, "@game" => game_name, "@minPasses" => MIN_PASSES_FOR_CORNER },
            |r| {
                corners.push(PersonalCornerBenchmark {
                    corner_number: r.m_int32(0)?,
                    total_passes: r.m_int32(1)?,
                    avg_entry_speed: safe_float(r, 2)?,
                    best_entry_speed: safe_float(r, 3)?,
                    avg_min_speed: safe_float(r, 4)?,
                    best_min_speed: safe_float(r, 5)?,
                    avg_exit_speed: safe_float(r, 6)?,
                    best_exit_speed: safe_float(r, 7)?,
                    avg_brake_distance: safe_float(r, 8)?,
                    best_brake_distance: safe_float(r, 9)?,
                    trail_braking_pct: safe_float(r, 10)?,
                });
                Ok(())
            },
        )?;

        Ok(if corners.is_empty() { None } else { Some(corners) })
    }

    /// Fetch community track benchmark from server API.
    pub fn fetch_community_benchmark(&self, track: &str, car: &str, game_name: &str) -> Option<CommunityBenchmark> {
        let data = self.api_client?.get_track_benchmark(track, car, game_name)?;
        parse_community_benchmark(&data)
    }

    pub fn fetch_community_corner_benchmarks(&self, track: &str, car: &str, game_name: &str) -> Option<Vec<CommunityCornerBenchmark>> {
        let data = self.api_client?.get_corner_benchmarks(track, car, game_name)?;
        parse_community_corner_benchmarks(&data)
    }

    /// `weather`: "dry" in the C# unless the caller says otherwise.
    pub fn fetch_community_setup_benchmark(
        &self,
        track: &str,
        car: &str,
        game_name: &str,
        weather: &str,
    ) -> Option<CommunitySetupBenchmark> {
        let data = self.api_client?.get_setup_benchmark(track, car, game_name, weather)?;
        parse_community_setup_benchmark(&data)
    }
}

// ── What the server answered ────────────────────────────────────────────────

/// A number of the answer that is no number for its field: the C# `GetInt32` throws on "3.5" and the whole answer is
/// dropped.
struct NotANumber;

/// `TryGetProperty`: a member of an object; nothing in anything else (the C# throws there, and the answer is
/// dropped just the same).
fn member<'v>(el: &'v Value, prop: &str) -> Result<Option<&'v Value>, NotANumber> {
    match el {
        Value::Object(map) => Ok(map.get(prop)),
        _ => Err(NotANumber),
    }
}

fn get_nullable_float(el: &Value, prop: &str) -> Result<Option<f32>, NotANumber> {
    match member(el, prop)? {
        Some(Value::Number(n)) => {
            let value = n.as_f64().ok_or(NotANumber)? as f32;
            // (`GetSingle` refuses a number a float cannot hold)
            if value.is_finite() {
                Ok(Some(value))
            } else {
                Err(NotANumber)
            }
        }
        _ => Ok(None),
    }
}

fn get_float(el: &Value, prop: &str) -> Result<f32, NotANumber> {
    Ok(get_nullable_float(el, prop)?.unwrap_or(0.0))
}

fn get_int(el: &Value, prop: &str) -> Result<i32, NotANumber> {
    match member(el, prop)? {
        Some(Value::Number(n)) => n.as_i64().and_then(|v| i32::try_from(v).ok()).ok_or(NotANumber),
        _ => Ok(0),
    }
}

/// The community's lap times on a track with a car, from the answer of `/api/benchmarks/track`; `None` when the
/// answer holds none.
pub fn parse_community_benchmark(json: &Value) -> Option<CommunityBenchmark> {
    let read = || -> Result<Option<CommunityBenchmark>, NotANumber> {
        let Some(b) = member(json, "benchmark")? else { return Ok(None) };
        Ok(Some(CommunityBenchmark {
            best_lap: get_float(b, "best_lap")?,
            avg_lap: get_float(b, "avg_lap")?,
            median_lap: get_float(b, "median_lap")?,
            p10_lap: get_float(b, "p10_lap")?,
            p25_lap: get_float(b, "p25_lap")?,
            p75_lap: get_float(b, "p75_lap")?,
            p90_lap: get_float(b, "p90_lap")?,
            unique_drivers: get_int(b, "unique_drivers")?,
            total_valid_laps: get_int(b, "total_valid_laps")?,
            player_percentile: None,
        }))
    };
    read().ok().flatten()
}

/// The community's corners, from the answer of `/api/benchmarks/corners`; `None` when the answer holds none.
pub fn parse_community_corner_benchmarks(json: &Value) -> Option<Vec<CommunityCornerBenchmark>> {
    let read = || -> Result<Option<Vec<CommunityCornerBenchmark>>, NotANumber> {
        let Some(Value::Array(corners)) = member(json, "corners")? else { return Ok(None) };
        let mut result = Vec::new();
        for c in corners {
            result.push(CommunityCornerBenchmark {
                corner_number: get_int(c, "corner_number")?,
                p50_entry_speed: get_float(c, "p50_entry_speed")?,
                p90_entry_speed: get_float(c, "p90_entry_speed")?,
                p50_min_speed: get_float(c, "p50_min_speed")?,
                p90_min_speed: get_float(c, "p90_min_speed")?,
                p50_exit_speed: get_float(c, "p50_exit_speed")?,
                p90_exit_speed: get_float(c, "p90_exit_speed")?,
                avg_brake_distance: get_float(c, "avg_brake_distance")?,
                trail_braking_pct: get_float(c, "trail_braking_pct")?,
            });
        }
        Ok(if result.is_empty() { None } else { Some(result) })
    };
    read().ok().flatten()
}

/// The community's setups, from the answer of `/api/benchmarks/setup`; `None` when the answer holds none.
pub fn parse_community_setup_benchmark(json: &Value) -> Option<CommunitySetupBenchmark> {
    let read = || -> Result<Option<CommunitySetupBenchmark>, NotANumber> {
        let Some(b) = member(json, "benchmark")? else { return Ok(None) };
        Ok(Some(CommunitySetupBenchmark {
            avg_wing_front: get_nullable_float(b, "avg_wing_front")?,
            avg_wing_rear: get_nullable_float(b, "avg_wing_rear")?,
            avg_brake_bias: get_nullable_float(b, "avg_brake_bias")?,
            avg_traction_control: get_nullable_float(b, "avg_traction_control")?,
            avg_anti_lock: get_nullable_float(b, "avg_anti_lock")?,
            avg_tyre_pressure_fl: get_nullable_float(b, "avg_tyre_pressure_fl")?,
            avg_tyre_pressure_fr: get_nullable_float(b, "avg_tyre_pressure_fr")?,
            avg_tyre_pressure_rl: get_nullable_float(b, "avg_tyre_pressure_rl")?,
            avg_tyre_pressure_rr: get_nullable_float(b, "avg_tyre_pressure_rr")?,
            avg_ride_height_fl: get_nullable_float(b, "avg_ride_height_fl")?,
            avg_ride_height_fr: get_nullable_float(b, "avg_ride_height_fr")?,
            avg_ride_height_rl: get_nullable_float(b, "avg_ride_height_rl")?,
            avg_ride_height_rr: get_nullable_float(b, "avg_ride_height_rr")?,
            top20_avg_lap: get_nullable_float(b, "top20_avg_lap")?,
            unique_drivers: get_int(b, "unique_drivers")?,
        }))
    };
    read().ok().flatten()
}

// ── Helpers ─────────────────────────────────────────────────────────────────

/// Where the player's best lap stands among the community's (95 = faster than nearly everyone), or `None` when the
/// community has no percentiles.
pub fn calculate_percentile(player_best: f32, bench: &CommunityBenchmark) -> Option<i32> {
    if bench.p10_lap <= 0.0 || bench.p90_lap <= 0.0 {
        return None;
    }
    if player_best <= bench.p10_lap {
        return Some(95);
    }
    if player_best >= bench.p90_lap {
        return Some(5);
    }

    // Linear interpolation between percentile breakpoints
    let breakpoints: [(f32, i32); 5] =
        [(bench.p10_lap, 90), (bench.p25_lap, 75), (bench.median_lap, 50), (bench.p75_lap, 25), (bench.p90_lap, 10)];

    for pair in breakpoints.windows(2) {
        let ((lap, pct), (next_lap, next_pct)) = (pair[0], pair[1]);
        if player_best >= lap && player_best <= next_lap {
            let range = next_lap - lap;
            if range <= 0.0 {
                return Some(pct);
            }
            let ratio = (player_best - lap) / range;
            return Some((pct as f32 - ratio * (pct - next_pct) as f32) as i32);
        }
    }
    Some(50)
}

fn percentile(sorted: &[f32], p: f32) -> f32 {
    let idx = ((sorted.len() as f32 * p) as i64).clamp(0, sorted.len() as i64 - 1);
    sorted[idx as usize]
}

fn std_dev(values: &[f32]) -> f32 {
    if values.len() < 2 {
        return 0.0;
    }
    // (`double avg = values.Average()`: the float average, widened)
    let avg = f64::from(super::text::average(values.iter().copied()).unwrap_or(0.0));
    let sum: f64 = values.iter().map(|v| (f64::from(*v) - avg) * (f64::from(*v) - avg)).sum();
    (sum / values.len() as f64).sqrt() as f32
}

fn safe_float(r: &Row, ord: usize) -> StoreResult<f32> {
    if r.m_is_null(ord)? {
        Ok(0.0)
    } else {
        r.m_float(ord)
    }
}

// ── Benchmark Data Models ───────────────────────────────────────────────────

#[derive(Debug, Clone, PartialEq, Default)]
pub struct MergedBenchmark {
    pub personal: Option<PersonalBenchmark>,
    pub community: Option<CommunityBenchmark>,
    pub personal_corners: Option<Vec<PersonalCornerBenchmark>>,
    pub community_corners: Option<Vec<CommunityCornerBenchmark>>,
    pub community_setup: Option<CommunitySetupBenchmark>,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct PersonalBenchmark {
    pub best_lap: f32,
    pub avg_lap: f32,
    pub median_lap: f32,
    pub p10_lap: f32,
    pub p25_lap: f32,
    pub p75_lap: f32,
    pub p90_lap: f32,
    pub std_dev: f32,
    pub total_sessions: i32,
    pub total_valid_laps: i32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct PersonalCornerBenchmark {
    pub corner_number: i32,
    pub total_passes: i32,
    pub avg_entry_speed: f32,
    pub best_entry_speed: f32,
    pub avg_min_speed: f32,
    pub best_min_speed: f32,
    pub avg_exit_speed: f32,
    pub best_exit_speed: f32,
    pub avg_brake_distance: f32,
    pub best_brake_distance: f32,
    pub trail_braking_pct: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct CommunityBenchmark {
    pub best_lap: f32,
    pub avg_lap: f32,
    pub median_lap: f32,
    pub p10_lap: f32,
    pub p25_lap: f32,
    pub p75_lap: f32,
    pub p90_lap: f32,
    pub unique_drivers: i32,
    pub total_valid_laps: i32,
    pub player_percentile: Option<i32>,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct CommunityCornerBenchmark {
    pub corner_number: i32,
    pub p50_entry_speed: f32,
    pub p90_entry_speed: f32,
    pub p50_min_speed: f32,
    pub p90_min_speed: f32,
    pub p50_exit_speed: f32,
    pub p90_exit_speed: f32,
    pub avg_brake_distance: f32,
    pub trail_braking_pct: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct CommunitySetupBenchmark {
    pub avg_wing_front: Option<f32>,
    pub avg_wing_rear: Option<f32>,
    pub avg_brake_bias: Option<f32>,
    pub avg_traction_control: Option<f32>,
    pub avg_anti_lock: Option<f32>,
    pub avg_tyre_pressure_fl: Option<f32>,
    pub avg_tyre_pressure_fr: Option<f32>,
    pub avg_tyre_pressure_rl: Option<f32>,
    pub avg_tyre_pressure_rr: Option<f32>,
    pub avg_ride_height_fl: Option<f32>,
    pub avg_ride_height_fr: Option<f32>,
    pub avg_ride_height_rl: Option<f32>,
    pub avg_ride_height_rr: Option<f32>,
    pub top20_avg_lap: Option<f32>,
    pub unique_drivers: i32,
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn the_community_benchmarks_are_read_from_the_servers_answer() {
        let track = parse_community_benchmark(&json!({ "benchmark": {
            "best_lap": 88.5, "avg_lap": 92.25, "median_lap": 91.5, "p10_lap": 89.5, "p25_lap": 90.5, "p75_lap": 93.5,
            "p90_lap": 96.5, "unique_drivers": 12, "total_valid_laps": 340, "extra": "x" } }))
        .unwrap();
        assert_eq!((track.best_lap, track.p90_lap, track.unique_drivers, track.total_valid_laps), (88.5, 96.5, 12, 340));
        assert_eq!(parse_community_benchmark(&json!({ "error": "none" })), None);
        // A whole number written as a fraction is no int for the C# either: the answer is dropped
        assert_eq!(parse_community_benchmark(&json!({ "benchmark": { "unique_drivers": 3.5 } })), None);
        // A text where a number belongs counts as missing
        assert_eq!(parse_community_benchmark(&json!({ "benchmark": { "best_lap": "88.5" } })).unwrap().best_lap, 0.0);

        let corners = parse_community_corner_benchmarks(&json!({ "corners": [
            { "corner_number": 1, "p50_entry_speed": 180.5, "p90_min_speed": 92.0, "trail_braking_pct": 64.0 },
            { "corner_number": 2 } ] }))
        .unwrap();
        assert_eq!(corners.len(), 2);
        assert_eq!((corners[0].corner_number, corners[0].p50_entry_speed, corners[0].p90_min_speed), (1, 180.5, 92.0));
        assert_eq!(parse_community_corner_benchmarks(&json!({ "corners": [] })), None);
        assert_eq!(parse_community_corner_benchmarks(&json!({ "corners": {} })), None);

        let setup = parse_community_setup_benchmark(&json!({ "benchmark": {
            "avg_wing_rear": 7.5, "avg_brake_bias": null, "top20_avg_lap": 90.25, "unique_drivers": 8 } }))
        .unwrap();
        assert_eq!((setup.avg_wing_rear, setup.avg_brake_bias, setup.avg_wing_front), (Some(7.5), None, None));
        assert_eq!((setup.top20_avg_lap, setup.unique_drivers), (Some(90.25), 8));
    }

    #[test]
    fn percentiles_of_a_sorted_list_and_the_spread() {
        let times = [90.0, 91.0, 92.0, 93.0, 94.0, 95.0, 96.0, 97.0, 98.0, 99.0];
        assert_eq!(percentile(&times, 0.50), 95.0);
        assert_eq!(percentile(&times, 0.10), 91.0);
        assert_eq!(percentile(&times, 0.90), 99.0);
        assert_eq!(percentile(&[90.0], 0.90), 90.0);
        assert_eq!(std_dev(&[2.0, 4.0, 4.0, 4.0, 5.0, 5.0, 7.0, 9.0]), 2.0);
        assert_eq!(std_dev(&[5.0]), 0.0);
    }
}
