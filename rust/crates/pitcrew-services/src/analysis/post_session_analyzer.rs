//! Port of `PostSessionAnalyzer.cs`: the analysis of a session after it was driven, from the local database (lap
//! times, braking, throttle, steering, g-forces, tyres, ride height, sectors, corners, safety, brakes, fuel). Works
//! without a server.
//!
//! The C# reads through a read connection of `Microsoft.Data.Sqlite`, which lets SQLite convert a value and refuses
//! only NULL; the columns are read here the same way (`MdsRow`). A part of the analysis that fails is left out
//! (`None`), as the C# `try { ... } catch { }` around each part does.
//!
//! [`off_frame_sql`] and [`count_events`] are also in `storage::memory`, which was ported first and keeps its copy;
//! the two are the same (a test here holds them to each other).

use super::session_corners::SessionCorners;
use super::stand_ins::Texts;
use super::text::{average, max};
use crate::storage::dotnet::{convert_to_f64, convert_to_i64, p, query, query_first, scalar, DateTime, MdsRow, StoreResult};
use crate::storage::local_telemetry_store::resolve_telemetry_lap;
use crate::storage::LocalTelemetryStore;
use pitcrew_core::championship::dotnet::contains_ignore_case;
use pitcrew_core::coaching::{FindingKind, TrackSurface};
use pitcrew_core::models::tyre_wear_scale::to_worn_fraction;
use rusqlite::types::Value;
use rusqlite::{Connection, Row};
use std::collections::HashSet;

const MS_TO_KMH: f32 = 3.6;

// AMS2 crash states (SharedMemory.h): 1 is off track (counted as an off), 2 hit a large object, 3 spinning, 4 rolling
const CRASH_FROM: i32 = 2;
// Frames (the app saves about 20 a second) without the condition before a new off or crash counts
const OFF_GAP_FRAMES: i64 = 20;
const CRASH_GAP_FRAMES: i64 = 40;

/// A tyre pressure in bar from what the game gave: kPa (AMS2, LMU: about 150-250), psi (AC: about 20-35) or bar.
pub fn pressure_bar(value: f32) -> f32 {
    if value > 60.0 {
        value / 100.0
    } else if value > 8.0 {
        value * 0.068_947_6
    } else {
        value
    }
}

/// SQL for TrackSurface.IsOff on a telemetry row: three wheels without grip, or two with none on the track.
pub(crate) fn off_frame_sql() -> String {
    fn count(codes: &[u32]) -> String {
        let list = codes.iter().map(u32::to_string).collect::<Vec<_>>().join(",");
        ["fl", "fr", "rl", "rr"].iter().map(|w| format!("(terrain_{w} IN ({list}))")).collect::<Vec<_>>().join(" + ")
    }
    let no_grip = count(TrackSurface::no_grip_codes());
    let track = count(TrackSurface::track_codes());
    format!("(({no_grip}) >= 3 OR (({no_grip}) >= 2 AND ({track}) = 0))")
}

/// Separate events among the frame ids where something happened: a new one after more than `gap` frames without.
pub(crate) fn count_events(ids: &[i64], gap: i64) -> i32 {
    let mut events = 0;
    let mut last = i64::MIN;
    for id in ids {
        if last == i64::MIN || id - last > gap {
            events += 1;
        }
        last = *id;
    }
    events
}

/// `GetFloatSafe`: 0 for NULL.
fn float_safe(r: &Row, i: usize) -> StoreResult<f32> {
    if r.m_is_null(i)? {
        Ok(0.0)
    } else {
        r.m_float(i)
    }
}

/// `GetLongSafe`: 0 for NULL.
fn long_safe(r: &Row, i: usize) -> StoreResult<i64> {
    if r.m_is_null(i)? {
        Ok(0)
    } else {
        r.m_int64(i)
    }
}

/// `(float)count / total * 100`.
fn percent(count: i64, total: i64) -> f32 {
    count as f32 / total as f32 * 100.0
}

/// Post-session telemetry analysis engine. Queries the local SQLite database and computes deep metrics for coaching.
pub struct PostSessionAnalyzer<'a> {
    store: &'a LocalTelemetryStore,
    texts: &'a dyn Texts,
}

impl<'a> PostSessionAnalyzer<'a> {
    pub fn new(store: &'a LocalTelemetryStore, texts: &'a dyn Texts) -> Self {
        PostSessionAnalyzer { store, texts }
    }

    /// Run full post-session analysis on a completed session. An error is what the C# lets through: no database, or
    /// a session or lap row with a NULL where the app never writes one.
    pub fn analyze_session(&self, session_id: i64) -> StoreResult<SessionAnalysis> {
        let mut analysis = SessionAnalysis { session_id, ..SessionAnalysis::default() };

        let conn = self.store.create_read_connection()?;
        let conn = &conn;

        // Load session metadata
        load_session_meta(conn, session_id, &mut analysis)?;

        // Load lap times
        let lap_times = load_lap_times(conn, session_id)?;
        analysis.valid_laps = lap_times.iter().filter(|l| l.valid).cloned().collect();
        analysis.lap_times = lap_times;

        if analysis.valid_laps.is_empty() {
            analysis.has_data = false;
            return Ok(analysis);
        }

        analysis.has_data = true;

        // Compute total frames for percentage calculations
        let total_frames = count_telemetry_frames(conn, session_id)?;
        analysis.total_frames = total_frames;

        // Core lap time statistics
        self.compute_lap_time_stats(&mut analysis);

        // Before the safety metrics: crashes per hour need it (it came last and the rate was always 0)
        if let Ok(minutes) = calc_duration_minutes(conn, session_id, &analysis) {
            analysis.duration_minutes = minutes;
        }

        // === ENHANCED TELEMETRY ANALYSIS ===
        analysis.braking_analysis = calc_braking_analysis(conn, session_id).ok();
        analysis.throttle_analysis = calc_throttle_analysis(conn, session_id).ok();
        analysis.steering_analysis = calc_steering_analysis(conn, session_id).ok();
        analysis.g_force_analysis = calc_g_force_analysis(conn, session_id).ok();
        analysis.tyre_degradation = self.calc_tyre_degradation(conn, session_id, &analysis.valid_laps).ok();
        analysis.ride_height_analysis = calc_ride_height_analysis(conn, session_id).ok();
        analysis.tyre_surface_analysis = self.calc_tyre_surface_analysis(conn, session_id).ok();
        analysis.driving_metrics = calc_driving_metrics(conn, session_id).ok();
        analysis.sector_analysis = calc_sector_analysis(conn, session_id).ok();
        analysis.corner_analysis = self.calc_corner_analysis(session_id);
        analysis.safety_metrics = calc_safety_metrics(conn, session_id, &analysis).ok();
        analysis.brake_temperatures = calc_brake_temperatures(conn, session_id).ok();
        analysis.fuel_analysis = calc_fuel_analysis(conn, session_id, &analysis).ok();

        Ok(analysis)
    }

    // ── Lap Time Statistics ─────────────────────────────────────────────────

    fn compute_lap_time_stats(&self, analysis: &mut SessionAnalysis) {
        let l = self.texts;
        let times: Vec<f32> = analysis.valid_laps.iter().map(|lap| lap.lap_time).collect();
        if times.is_empty() {
            return;
        }

        analysis.best_lap_time = times.iter().copied().fold(times[0], |a, b| if b < a { b } else { a });
        analysis.worst_lap_time = times.iter().copied().fold(times[0], |a, b| if b > a { b } else { a });
        analysis.avg_lap_time = average(times.iter().copied()).unwrap_or(0.0);

        // Consistency the way Jack measures it while driving (CoachingEngine): over the laps within 2 % of the best.
        // A lap the game calls valid can still be an out-lap, a standing start, a pit stop or a spin: on the server
        // 21 % of valid laps were more than 7 % off their session's best (21 October 2026), and over all of them 87 %
        // of sessions came out "very weak" while Jack had told the same drivers they were consistent.
        let best = analysis.best_lap_time;
        let comparable: Vec<f32> = times.iter().copied().filter(|t| *t <= best * 1.07).collect();
        let close: Vec<f32> = times.iter().copied().filter(|t| *t <= best * 1.02).collect();
        let for_consistency = if close.len() >= 3 { &close } else { &comparable };
        let mean = average(for_consistency.iter().copied()).unwrap_or(0.0);
        analysis.lap_time_mad = average(for_consistency.iter().map(|t| (t - mean).abs())).unwrap_or(0.0);
        analysis.consistency_laps = for_consistency.len() as i32;
        let cmean = average(comparable.iter().copied()).unwrap_or(0.0);
        analysis.lap_time_std = average(comparable.iter().map(|t| (t - cmean) * (t - cmean))).unwrap_or(0.0).sqrt();

        // Consistency rating (matching CoachingEngine thresholds)
        let mad = analysis.lap_time_mad;
        analysis.consistency_rating = l.get(if mad < 0.10 {
            "ui.analysis.cons_elite"
        } else if mad < 0.30 {
            "ui.analysis.cons_good"
        } else if mad < 0.50 {
            "ui.analysis.cons_average"
        } else if mad < 1.0 {
            "ui.analysis.cons_weak"
        } else {
            "ui.analysis.cons_very_weak"
        });

        // Lap time trend (improving, stable, degrading), over the comparable laps in the order they were driven
        let in_order: Vec<f32> =
            analysis.valid_laps.iter().filter(|lap| lap.lap_time <= best * 1.07).map(|lap| lap.lap_time).collect();
        if in_order.len() >= 4 {
            let half = in_order.len() / 2;
            let first_half = average(in_order[..half].iter().copied()).unwrap_or(0.0);
            let second_half = average(in_order[half..].iter().copied()).unwrap_or(0.0);
            let delta = second_half - first_half;
            analysis.lap_time_trend_seconds = delta;

            analysis.lap_time_trend = l.get(if delta < -0.3 {
                "ui.analysis.trend_improving"
            } else if delta > 0.3 {
                "ui.analysis.trend_deteriorating"
            } else {
                "ui.analysis.trend_stable"
            });
        }

        // Per-lap detail
        analysis.lap_times_detail = analysis
            .valid_laps
            .iter()
            .map(|lap| LapDetail {
                lap: lap.lap_number,
                time: lap.lap_time,
                delta_to_best: lap.lap_time - best,
                sector1: lap.sector1,
                sector2: lap.sector2,
                sector3: lap.sector3,
            })
            .collect();
    }

    // ── Tyre Degradation ────────────────────────────────────────────────────

    fn calc_tyre_degradation(
        &self,
        conn: &Connection,
        session_id: i64,
        valid_laps: &[LapTimeEntry],
    ) -> StoreResult<TyreDegradationResult> {
        let mut result = TyreDegradationResult::default();

        for lap in valid_laps {
            // The lap_times number is one higher than telemetry.lap for the same lap
            let telemetry_lap = resolve_telemetry_lap(conn, session_id, lap.lap_number, Some(f64::from(lap.lap_time)))?;
            query_first(
                conn,
                "
                SELECT AVG(tyre_temp_fl), AVG(tyre_temp_fr), AVG(tyre_temp_rl), AVG(tyre_temp_rr),
                       AVG(tyre_wear_fl), AVG(tyre_wear_fr), AVG(tyre_wear_rl), AVG(tyre_wear_rr)
                FROM telemetry WHERE session_id = @sid AND lap = @lap",
                &p! { "@sid" => session_id, "@lap" => telemetry_lap },
                |r| {
                    result.per_lap_data.push(TyreLapData {
                        lap: lap.lap_number,
                        avg_temp_fl: float_safe(r, 0)?,
                        avg_temp_fr: float_safe(r, 1)?,
                        avg_temp_rl: float_safe(r, 2)?,
                        avg_temp_rr: float_safe(r, 3)?,
                        // The worn fraction (older AC recordings hold the grip left, 100 = new: TyreWearScale)
                        wear_fl: to_worn_fraction(float_safe(r, 4)?),
                        wear_fr: to_worn_fraction(float_safe(r, 5)?),
                        wear_rl: to_worn_fraction(float_safe(r, 6)?),
                        wear_rr: to_worn_fraction(float_safe(r, 7)?),
                    });
                    Ok(())
                },
            )?;
        }

        // Calculate tyre temp trend
        let laps = result.per_lap_data.clone();
        if laps.len() >= 3 {
            let all_four = |d: &TyreLapData| (d.avg_temp_fl + d.avg_temp_fr + d.avg_temp_rl + d.avg_temp_rr) / 4.0;
            let first_avg = average(laps[..laps.len() / 3].iter().map(all_four)).unwrap_or(0.0);
            let last_avg = average(laps[laps.len() * 2 / 3..].iter().map(all_four)).unwrap_or(0.0);

            let change = last_avg - first_avg;
            result.temp_trend = self.texts.get(if change > 5.0 {
                "ui.analysis.temp_rising"
            } else if change < -3.0 {
                "ui.analysis.temp_falling"
            } else {
                "ui.analysis.trend_stable"
            });
        }

        // Total wear per wheel over the session, in percent: last lap minus first lap of the worn fraction. It was
        // first minus last, which only fits AC's falling grip value: AMS2 and LMU came out negative.
        if let (true, Some(first), Some(last)) = (laps.len() >= 2, laps.first(), laps.last()) {
            result.total_wear_fl = max(0.0, last.wear_fl - first.wear_fl) * 100.0;
            result.total_wear_fr = max(0.0, last.wear_fr - first.wear_fr) * 100.0;
            result.total_wear_rl = max(0.0, last.wear_rl - first.wear_rl) * 100.0;
            result.total_wear_rr = max(0.0, last.wear_rr - first.wear_rr) * 100.0;
        }

        Ok(result)
    }

    // ── Tyre Surface Analysis ───────────────────────────────────────────────

    fn calc_tyre_surface_analysis(&self, conn: &Connection, session_id: i64) -> StoreResult<TyreSurfaceAnalysisResult> {
        let l = self.texts;
        let mut result = TyreSurfaceAnalysisResult::default();

        let wheel_names = ["fl", "fr", "rl", "rr"];
        let wheel_labels = [l.get("tyre.fl"), l.get("tyre.fr"), l.get("tyre.rl"), l.get("tyre.rr")];

        for (w, label) in wheel_names.iter().zip(wheel_labels) {
            let sql = format!(
                "
                SELECT AVG(tyre_temp_left_{w}), AVG(tyre_temp_center_{w}), AVG(tyre_temp_right_{w}),
                       AVG(tyre_temp_{w}), AVG(tyre_pressure_{w})
                FROM telemetry WHERE session_id = @sid AND speed > 30
                AND tyre_temp_left_{w} > 0"
            );
            query_first(conn, &sql, &p! { "@sid" => session_id }, |r| {
                let inner = float_safe(r, 0)?;
                let center = float_safe(r, 1)?;
                let outer = float_safe(r, 2)?;
                let overall = float_safe(r, 3)?;
                let pressure = pressure_bar(float_safe(r, 4)?);

                // Auto-diagnosis
                let mut diagnosis = String::new();
                if inner > 0.0 && outer > 0.0 && center > 0.0 {
                    diagnosis = l.get(if inner > outer + 10.0 {
                        "ui.analysis.diag_camber_high"
                    } else if outer > inner + 10.0 {
                        "ui.analysis.diag_camber_low"
                    } else if center > (inner + outer) / 2.0 + 8.0 {
                        "ui.analysis.diag_over"
                    } else if center < (inner + outer) / 2.0 - 8.0 {
                        "ui.analysis.diag_under"
                    } else {
                        "ui.analysis.diag_balanced"
                    });
                }

                result.wheels.push(WheelSurfaceData {
                    wheel: label,
                    inner_temp: inner,
                    center_temp: center,
                    outer_temp: outer,
                    overall_temp: overall,
                    pressure,
                    diagnosis,
                });
                Ok(())
            })?;
        }

        Ok(result)
    }

    // ── Corner Analysis ─────────────────────────────────────────────────────

    /// The corners as Jack measures them (SessionCorners): the circuit's corner numbers and the same time lost as
    /// Jack on track and the AI coaches' tools (owner, 15 Oct 2026: everything says the same corner number). `None`
    /// when Jack can't measure the session: no corner map for the track yet, or (after 30 days) only the fastest
    /// lap's telemetry kept.
    ///
    /// The old corner table (corner_passes) is no longer used here. It numbered its corners in braking order, and
    /// placed on Jack's map by its brake points only about half of them matched Jack's minimum speed there on the
    /// eval sessions (22 Oct 2026; Laguna Seca 421: 1 of 9): it counts braking zones that are not corners. No corner
    /// section rather than one with the wrong corners.
    fn calc_corner_analysis(&self, session_id: i64) -> Option<CornerAnalysisResult> {
        // (`(int)sessionId`: the low 32 bits)
        let corners = SessionCorners::measure(self.store, session_id as i32)?.to_corner_analysis();
        (!corners.worst_corners.is_empty()).then_some(corners)
    }
}

// ── Session Metadata ────────────────────────────────────────────────────────

fn load_session_meta(conn: &Connection, session_id: i64, analysis: &mut SessionAnalysis) -> StoreResult<()> {
    let sql = "SELECT track, car, session_type, game_name, started_at, ended_at, \
            setup_brake_bias, setup_wing_front, setup_wing_rear, setup_fuel_capacity, \
            weather_ambient_temp, weather_track_temp, weather_rain_density, track_length, \
            setup_tyre_pressure_fl, setup_tyre_pressure_fr, setup_tyre_pressure_rl, setup_tyre_pressure_rr, \
            setup_anti_lock, setup_traction_control, \
            setup_ride_height_fl, setup_ride_height_fr, setup_ride_height_rl, setup_ride_height_rr \
            FROM sessions WHERE id = @id";
    query_first(conn, sql, &p! { "@id" => session_id }, |r| {
        let int = |i: usize| -> StoreResult<i32> {
            if r.m_is_null(i)? {
                Ok(0)
            } else {
                r.m_int32(i)
            }
        };
        analysis.track = r.m_string(0)?;
        analysis.car = r.m_string(1)?;
        analysis.session_type = r.m_string(2)?;
        analysis.game_name = if r.m_is_null(3)? { String::new() } else { r.m_string(3)? };
        analysis.started_at = r.m_string(4)?;
        analysis.ended_at = if r.m_is_null(5)? { None } else { Some(r.m_string(5)?) };
        analysis.setup_brake_bias = float_safe(r, 6)?;
        analysis.setup_wing_front = float_safe(r, 7)?;
        analysis.setup_wing_rear = float_safe(r, 8)?;
        analysis.fuel_capacity = float_safe(r, 9)?;
        analysis.ambient_temp = float_safe(r, 10)?;
        analysis.track_temp = float_safe(r, 11)?;
        analysis.rain_density = float_safe(r, 12)?;
        analysis.track_length = float_safe(r, 13)?;
        analysis.setup_tyre_pressure_fl = float_safe(r, 14)?;
        analysis.setup_tyre_pressure_fr = float_safe(r, 15)?;
        analysis.setup_tyre_pressure_rl = float_safe(r, 16)?;
        analysis.setup_tyre_pressure_rr = float_safe(r, 17)?;
        analysis.setup_anti_lock = int(18)?;
        analysis.setup_traction_control = int(19)?;
        analysis.setup_ride_height_fl = float_safe(r, 20)?;
        analysis.setup_ride_height_fr = float_safe(r, 21)?;
        analysis.setup_ride_height_rl = float_safe(r, 22)?;
        analysis.setup_ride_height_rr = float_safe(r, 23)?;
        Ok(())
    })?;
    Ok(())
}

fn load_lap_times(conn: &Connection, session_id: i64) -> StoreResult<Vec<LapTimeEntry>> {
    let mut laps = Vec::new();
    query(
        conn,
        "SELECT lap_number, lap_time, sector1, sector2, sector3, valid \
            FROM lap_times WHERE session_id = @sid ORDER BY lap_number",
        &p! { "@sid" => session_id },
        |r| {
            laps.push(LapTimeEntry {
                lap_number: r.m_int32(0)?,
                lap_time: r.m_float(1)?,
                sector1: float_safe(r, 2)?,
                sector2: float_safe(r, 3)?,
                sector3: float_safe(r, 4)?,
                valid: r.m_int64(5)? != 0,
            });
            Ok(())
        },
    )?;
    Ok(laps)
}

fn count_telemetry_frames(conn: &Connection, session_id: i64) -> StoreResult<i64> {
    convert_to_i64(scalar(conn, "SELECT COUNT(*) FROM telemetry WHERE session_id = @sid", &p! { "@sid" => session_id })?)
}

// ── Braking Analysis ────────────────────────────────────────────────────────

fn calc_braking_analysis(conn: &Connection, session_id: i64) -> StoreResult<BrakingAnalysisResult> {
    let mut result = BrakingAnalysisResult::default();

    query_first(
        conn,
        "
            SELECT AVG(brake), MAX(brake),
                   SUM(CASE WHEN brake > 0.05 AND ABS(steering) > 0.05 THEN 1 ELSE 0 END) as trail_count,
                   SUM(CASE WHEN brake > 0.05 THEN 1 ELSE 0 END) as brake_count,
                   SUM(CASE WHEN brake > 0.8 THEN 1 ELSE 0 END) as heavy_count,
                   SUM(CASE WHEN brake > 0.3 AND brake <= 0.8 THEN 1 ELSE 0 END) as medium_count,
                   SUM(CASE WHEN brake > 0.05 AND brake <= 0.3 THEN 1 ELSE 0 END) as light_count,
                   COUNT(*) as total
            FROM telemetry WHERE session_id = @sid AND speed > 10",
        &p! { "@sid" => session_id },
        |r| {
            result.avg_brake_pressure = float_safe(r, 0)?;
            result.max_brake_pressure = float_safe(r, 1)?;
            let trail_count = long_safe(r, 2)?;
            let brake_count = long_safe(r, 3)?;
            let heavy_count = long_safe(r, 4)?;
            let medium_count = long_safe(r, 5)?;
            let light_count = long_safe(r, 6)?;
            let total = long_safe(r, 7)?;

            result.trail_braking_ratio = if brake_count > 0 { percent(trail_count, brake_count) } else { 0.0 };
            result.heavy_braking_pct = if total > 0 { percent(heavy_count, total) } else { 0.0 };
            result.medium_braking_pct = if total > 0 { percent(medium_count, total) } else { 0.0 };
            result.light_braking_pct = if total > 0 { percent(light_count, total) } else { 0.0 };
            Ok(())
        },
    )?;

    // Brake-steer overlap (throttle-brake overlap counted separately)
    query_first(
        conn,
        "
            SELECT SUM(CASE WHEN brake > 0.1 AND throttle > 0.1 THEN 1 ELSE 0 END),
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 10",
        &p! { "@sid" => session_id },
        |r| {
            let overlap = long_safe(r, 0)?;
            let total = long_safe(r, 1)?;
            result.brake_throttle_overlap_pct = if total > 0 { percent(overlap, total) } else { 0.0 };
            Ok(())
        },
    )?;

    Ok(result)
}

// ── Throttle Analysis ───────────────────────────────────────────────────────

fn calc_throttle_analysis(conn: &Connection, session_id: i64) -> StoreResult<ThrottleAnalysisResult> {
    let mut result = ThrottleAnalysisResult::default();

    query_first(
        conn,
        "
            SELECT SUM(CASE WHEN throttle > 0.95 THEN 1 ELSE 0 END) as full_throttle,
                   SUM(CASE WHEN throttle > 0.3 AND throttle <= 0.95 THEN 1 ELSE 0 END) as partial,
                   SUM(CASE WHEN throttle > 0.05 AND throttle <= 0.3 THEN 1 ELSE 0 END) as light,
                   SUM(CASE WHEN throttle <= 0.05 AND brake <= 0.05 THEN 1 ELSE 0 END) as coasting,
                   AVG(CASE WHEN throttle > 0.05 THEN throttle ELSE NULL END) as avg_when_accel,
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 10",
        &p! { "@sid" => session_id },
        |r| {
            let full_throttle = long_safe(r, 0)?;
            let partial = long_safe(r, 1)?;
            let light = long_safe(r, 2)?;
            let coasting = long_safe(r, 3)?;
            result.avg_throttle_when_accelerating = float_safe(r, 4)?;
            let total = long_safe(r, 5)?;

            if total > 0 {
                result.full_throttle_pct = percent(full_throttle, total);
                result.partial_throttle_pct = percent(partial, total);
                result.light_throttle_pct = percent(light, total);
                result.coasting_pct = percent(coasting, total);
            }
            Ok(())
        },
    )?;

    Ok(result)
}

// ── Steering Analysis ───────────────────────────────────────────────────────

fn calc_steering_analysis(conn: &Connection, session_id: i64) -> StoreResult<SteeringAnalysisResult> {
    let mut result = SteeringAnalysisResult::default();

    query_first(
        conn,
        "
            SELECT MAX(ABS(steering)), AVG(ABS(steering)),
                   SUM(CASE WHEN steering > 0.05 THEN 1 ELSE 0 END) as right_count,
                   SUM(CASE WHEN steering < -0.05 THEN 1 ELSE 0 END) as left_count,
                   SUM(CASE WHEN ABS(steering) <= 0.05 THEN 1 ELSE 0 END) as straight_count,
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 10",
        &p! { "@sid" => session_id },
        |r| {
            result.max_steering_angle = float_safe(r, 0)?;
            result.avg_steering_angle = float_safe(r, 1)?;
            let right = long_safe(r, 2)?;
            let left = long_safe(r, 3)?;
            let straight = long_safe(r, 4)?;
            let total = long_safe(r, 5)?;

            if total > 0 {
                result.turning_right_pct = percent(right, total);
                result.turning_left_pct = percent(left, total);
                result.straight_pct = percent(straight, total);
            }
            Ok(())
        },
    )?;

    Ok(result)
}

// ── G-Force Analysis ────────────────────────────────────────────────────────

fn calc_g_force_analysis(conn: &Connection, session_id: i64) -> StoreResult<GForceAnalysisResult> {
    let mut result = GForceAnalysisResult::default();
    // Note: local_accel_x = lateral, local_accel_y = vertical, local_accel_z = longitudinal
    // Convert m/s² to G (divide by 9.81). +z points backwards, so braking is positive and
    // accelerating negative (as on the server, session_analyzer._calc_gforce_analysis).
    const G: f32 = 9.81;

    query_first(
        conn,
        "
            SELECT MAX(ABS(local_accel_x)) / @g,
                   AVG(ABS(local_accel_x)) / @g,
                   MAX(CASE WHEN local_accel_z > 0 THEN local_accel_z ELSE 0 END) / @g,
                   MAX(CASE WHEN local_accel_z < 0 THEN ABS(local_accel_z) ELSE 0 END) / @g
            FROM telemetry WHERE session_id = @sid AND speed > 20",
        &p! { "@sid" => session_id, "@g" => G },
        |r| {
            result.max_lateral_g = float_safe(r, 0)?;
            result.avg_lateral_g = float_safe(r, 1)?;
            result.max_braking_g = float_safe(r, 2)?;
            result.max_acceleration_g = float_safe(r, 3)?;
            Ok(())
        },
    )?;

    Ok(result)
}

// ── Ride Height Analysis ────────────────────────────────────────────────────

fn calc_ride_height_analysis(conn: &Connection, session_id: i64) -> StoreResult<RideHeightAnalysisResult> {
    let mut result = RideHeightAnalysisResult::default();

    // Stored in cm. Assetto Corsa sessions recorded before 22 October 2026 hold metres (0.07..0.33): a session whose
    // highest ride height stays under 1 is metres, as no car runs below 1 cm all session.
    let highest = match scalar(
        conn,
        "SELECT MAX(MAX(ride_height_fl, ride_height_fr, ride_height_rl, ride_height_rr))
                                FROM telemetry WHERE session_id = @sid AND speed > 30",
        &p! { "@sid" => session_id },
    )? {
        // (`is double h`: a whole number is no double)
        Some(Value::Real(h)) => h,
        _ => 0.0,
    };
    let to_cm: f64 = if highest > 0.0 && highest < 1.0 { 100.0 } else { 1.0 };

    query_first(
        conn,
        "
            SELECT AVG(ride_height_fl) * 10 * @cm, AVG(ride_height_fr) * 10 * @cm,
                   AVG(ride_height_rl) * 10 * @cm, AVG(ride_height_rr) * 10 * @cm,
                   MIN(ride_height_fl) * 10 * @cm, MIN(ride_height_fr) * 10 * @cm,
                   MIN(ride_height_rl) * 10 * @cm, MIN(ride_height_rr) * 10 * @cm,
                   SUM(CASE WHEN ride_height_fl * @cm < 0.5 OR ride_height_fr * @cm < 0.5
                            OR ride_height_rl * @cm < 0.5 OR ride_height_rr * @cm < 0.5 THEN 1 ELSE 0 END),
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 30",
        &p! { "@sid" => session_id, "@cm" => to_cm },
        |r| {
            result.avg_fl_mm = float_safe(r, 0)?;
            result.avg_fr_mm = float_safe(r, 1)?;
            result.avg_rl_mm = float_safe(r, 2)?;
            result.avg_rr_mm = float_safe(r, 3)?;
            result.min_fl_mm = float_safe(r, 4)?;
            result.min_fr_mm = float_safe(r, 5)?;
            result.min_rl_mm = float_safe(r, 6)?;
            result.min_rr_mm = float_safe(r, 7)?;

            let bottoming_frames = long_safe(r, 8)?;
            let total_frames = long_safe(r, 9)?;
            result.bottoming_pct = if total_frames > 0 { percent(bottoming_frames, total_frames) } else { 0.0 };

            // Rake = rear avg - front avg
            let front_avg = (result.avg_fl_mm + result.avg_fr_mm) / 2.0;
            let rear_avg = (result.avg_rl_mm + result.avg_rr_mm) / 2.0;
            result.rake_mm = rear_avg - front_avg;
            Ok(())
        },
    )?;

    Ok(result)
}

// ── Driving Metrics ─────────────────────────────────────────────────────────

fn calc_driving_metrics(conn: &Connection, session_id: i64) -> StoreResult<DrivingMetricsResult> {
    let mut result = DrivingMetricsResult::default();

    // moving, as the throttle analysis: standing in the box is no coasting
    query_first(
        conn,
        "
            SELECT SUM(CASE WHEN throttle > 0.95 THEN 1 ELSE 0 END) as full_throttle,
                   SUM(CASE WHEN throttle <= 0.05 AND brake <= 0.05 THEN 1 ELSE 0 END) as coasting,
                   SUM(CASE WHEN brake > 0.05 THEN 1 ELSE 0 END) as braking,
                   MAX(speed) as max_speed,
                   AVG(speed) as avg_speed,
                   COUNT(*)
            FROM telemetry WHERE session_id = @sid AND speed > 10",
        &p! { "@sid" => session_id },
        |r| {
            let full_throttle = long_safe(r, 0)?;
            let coasting = long_safe(r, 1)?;
            let braking = long_safe(r, 2)?;
            result.max_speed = float_safe(r, 3)? * MS_TO_KMH; // stored in m/s, reported in km/h
            result.avg_speed = float_safe(r, 4)? * MS_TO_KMH;
            let total = long_safe(r, 5)?;

            if total > 0 {
                result.full_throttle_pct = percent(full_throttle, total);
                result.coasting_pct = percent(coasting, total);
                result.braking_pct = percent(braking, total);
            }
            Ok(())
        },
    )?;

    Ok(result)
}

// ── Sector Analysis ─────────────────────────────────────────────────────────

fn calc_sector_analysis(conn: &Connection, session_id: i64) -> StoreResult<SectorAnalysisResult> {
    let mut result = SectorAnalysisResult::default();

    query_first(
        conn,
        "
            SELECT MIN(sector1), AVG(sector1),
                   MIN(sector2), AVG(sector2),
                   MIN(sector3), AVG(sector3)
            FROM lap_times WHERE session_id = @sid AND valid = 1
            AND sector1 > 0 AND sector2 > 0 AND sector3 > 0",
        &p! { "@sid" => session_id },
        |r| {
            result.best_sector1 = float_safe(r, 0)?;
            result.avg_sector1 = float_safe(r, 1)?;
            result.best_sector2 = float_safe(r, 2)?;
            result.avg_sector2 = float_safe(r, 3)?;
            result.best_sector3 = float_safe(r, 4)?;
            result.avg_sector3 = float_safe(r, 5)?;

            // Theoretical best = sum of best sectors
            result.theoretical_best = result.best_sector1 + result.best_sector2 + result.best_sector3;

            // Time loss per sector = avg - best
            result.time_loss_sector1 = result.avg_sector1 - result.best_sector1;
            result.time_loss_sector2 = result.avg_sector2 - result.best_sector2;
            result.time_loss_sector3 = result.avg_sector3 - result.best_sector3;
            Ok(())
        },
    )?;

    Ok(result)
}

// ── Safety Metrics ──────────────────────────────────────────────────────────

fn frame_ids(conn: &Connection, session_id: i64, condition: &str) -> StoreResult<Vec<i64>> {
    let mut ids = Vec::new();
    query(
        conn,
        &format!("SELECT id FROM telemetry WHERE session_id = @sid AND {condition} ORDER BY id"),
        &p! { "@sid" => session_id },
        |r| {
            ids.push(r.m_int64(0)?);
            Ok(())
        },
    )?;
    Ok(ids)
}

fn calc_safety_metrics(conn: &Connection, session_id: i64, analysis: &SessionAnalysis) -> StoreResult<SafetyMetricsResult> {
    let mut result = SafetyMetricsResult::default();

    // Valid laps percentage
    if !analysis.lap_times.is_empty() {
        result.valid_laps_pct = analysis.valid_laps.len() as f32 / analysis.lap_times.len() as f32 * 100.0;
    }

    // Offs and crashes only where the game reports them: Automobilista 2 gives the surface under each wheel and a
    // crash state, the other readers store 0. Until 21 October 2026 any wheel on a surface above 1 counted as off
    // track (a kerb, bumpy asphalt, the painted concrete) and every off (crash state 1) as a crash. The rule is the
    // server's track_surface.py now: TrackSurface.IsOff, and a crash is hitting something, spinning or rolling.
    result.surface_known = contains_ignore_case(&analysis.game_name, "Automobilista");
    result.damage_comparable = result.surface_known || contains_ignore_case(&analysis.game_name, "Le Mans Ultimate");
    if result.surface_known {
        let driving = convert_to_i64(scalar(
            conn,
            "SELECT COUNT(*) FROM telemetry WHERE session_id = @sid AND speed > 10",
            &p! { "@sid" => session_id },
        )?)?;
        let off_ids = frame_ids(conn, session_id, &format!("speed > 10 AND {}", off_frame_sql()))?;
        result.off_track_pct = if driving > 0 { off_ids.len() as f32 / driving as f32 * 100.0 } else { 0.0 };
        result.off_track_events = count_events(&off_ids, OFF_GAP_FRAMES);
        result.crash_count =
            count_events(&frame_ids(conn, session_id, &format!("crash_state >= {CRASH_FROM}"))?, CRASH_GAP_FRAMES);
    }

    // Damage total
    query_first(
        conn,
        "
            SELECT MAX(COALESCE(aero_damage, 0)), MAX(COALESCE(engine_damage, 0))
            FROM telemetry WHERE session_id = @sid",
        &p! { "@sid" => session_id },
        |r| {
            result.damage_total = float_safe(r, 0)? + float_safe(r, 1)?;
            Ok(())
        },
    )?;

    // Crashes per hour
    let duration_hrs = analysis.duration_minutes / 60.0;
    result.crashes_per_hour = if duration_hrs > 0.0 { result.crash_count as f32 / duration_hrs } else { 0.0 };

    Ok(result)
}

// ── Brake Temperature Analysis ──────────────────────────────────────────────

fn calc_brake_temperatures(conn: &Connection, session_id: i64) -> StoreResult<BrakeTemperatureResult> {
    let mut result = BrakeTemperatureResult::default();

    query_first(
        conn,
        "
            SELECT AVG(brake_temp_fl), AVG(brake_temp_fr), AVG(brake_temp_rl), AVG(brake_temp_rr),
                   MAX(brake_temp_fl), MAX(brake_temp_fr), MAX(brake_temp_rl), MAX(brake_temp_rr)
            FROM telemetry WHERE session_id = @sid AND speed > 30
            AND brake_temp_fl > 0",
        &p! { "@sid" => session_id },
        |r| {
            result.avg_fl = float_safe(r, 0)?;
            result.avg_fr = float_safe(r, 1)?;
            result.avg_rl = float_safe(r, 2)?;
            result.avg_rr = float_safe(r, 3)?;
            result.max_fl = float_safe(r, 4)?;
            result.max_fr = float_safe(r, 5)?;
            result.max_rl = float_safe(r, 6)?;
            result.max_rr = float_safe(r, 7)?;
            Ok(())
        },
    )?;

    Ok(result)
}

// ── Fuel Analysis ───────────────────────────────────────────────────────────

/// `obj != null ? Convert.ToSingle(obj) : 0`.
fn to_single_or_zero(value: Option<Value>) -> StoreResult<f32> {
    match value {
        None => Ok(0.0),
        some => Ok(convert_to_f64(some)? as f32),
    }
}

fn calc_fuel_analysis(conn: &Connection, session_id: i64, analysis: &SessionAnalysis) -> StoreResult<FuelAnalysisResult> {
    let mut result = FuelAnalysisResult::default();

    // First fuel reading
    result.fuel_start = to_single_or_zero(scalar(
        conn,
        "SELECT fuel_level FROM telemetry
            WHERE session_id = @sid AND fuel_level > 0 ORDER BY id LIMIT 1",
        &p! { "@sid" => session_id },
    )?)?;

    // Last fuel reading
    result.fuel_end = to_single_or_zero(scalar(
        conn,
        "SELECT fuel_level FROM telemetry
            WHERE session_id = @sid AND fuel_level > 0 ORDER BY id DESC LIMIT 1",
        &p! { "@sid" => session_id },
    )?)?;

    // Every reader stores the fuel as a share of the tank (0..1): in litres with the tank's size, when the session
    // has it
    if analysis.fuel_capacity > 0.0 && result.fuel_start <= 1.0 {
        result.fuel_start *= analysis.fuel_capacity;
        result.fuel_end *= analysis.fuel_capacity;
    }
    result.fuel_used_total = result.fuel_start - result.fuel_end;
    // Per lap: the median of what each completed lap burned (an invalid lap burns fuel too); a refuel, a reset in the
    // garage, a restart or a pit lap does not count. Start minus end divided by the valid laps overstated it, or went
    // negative after a refuel.
    let mut per_lap = median_lap_burn(conn, session_id, &analysis.lap_times)?;
    if per_lap > 0.0 && analysis.fuel_capacity > 0.0 {
        per_lap *= analysis.fuel_capacity;
    }
    let laps = analysis.lap_times.len();
    result.fuel_per_lap = if per_lap > 0.0 {
        per_lap
    } else if laps > 0 {
        result.fuel_used_total / laps as f32
    } else {
        0.0
    };

    // Wet session
    result.is_wet = analysis.rain_density > 0.1;

    Ok(result)
}

/// The median of the fuel burned within each completed lap (share of the tank), from the drops between frames; rises
/// and jumps of 2 % or more left out. 0 without data.
fn median_lap_burn(conn: &Connection, session_id: i64, laps: &[LapTimeEntry]) -> StoreResult<f32> {
    let tel_laps: HashSet<i32> = laps.iter().map(|l| l.lap_number - 1).collect(); // lap_times = telemetry.lap + 1
    let mut per_lap: Vec<f32> = Vec::new();
    query(
        conn,
        "SELECT lap, SUM(d) FROM (
                SELECT lap, LAG(fuel_level) OVER (PARTITION BY lap ORDER BY id) - fuel_level AS d FROM telemetry
                WHERE session_id = @sid AND fuel_level IS NOT NULL)
            WHERE d > 0 AND d < 0.02 GROUP BY lap",
        &p! { "@sid" => session_id },
        |r| {
            if !r.m_is_null(0)? && !r.m_is_null(1)? && tel_laps.contains(&r.m_int32(0)?) {
                per_lap.push(r.m_double(1)? as f32);
            }
            Ok(())
        },
    )?;
    if per_lap.is_empty() {
        return Ok(0.0);
    }
    per_lap.sort_by(|a, b| super::text::compare(*a, *b));
    Ok(per_lap[per_lap.len() / 2])
}

// ── Duration ────────────────────────────────────────────────────────────────

/// `(a - b).TotalMinutes`.
fn total_minutes(later: &DateTime, earlier: &DateTime) -> f64 {
    (later.ticks - earlier.ticks) as f64 / 600_000_000.0
}

/// The length of the session in minutes. The C# reads both times with a plain `DateTime.TryParse`, which turns a
/// time with a Z into the PC's local time: a session with the clocks going forward or back between its start and
/// its end comes out an hour longer or shorter there. Here both are moments on one clock.
fn calc_duration_minutes(conn: &Connection, session_id: i64, analysis: &SessionAnalysis) -> StoreResult<f32> {
    if let (false, Some(ended)) = (analysis.started_at.is_empty(), analysis.ended_at.as_deref().filter(|e| !e.is_empty())) {
        if let (Some(start), Some(end)) = (DateTime::try_parse(&analysis.started_at), DateTime::try_parse(ended)) {
            return Ok(total_minutes(&end, &start) as f32);
        }
    }
    // Not ended properly (the app closed, a crash): from the first to the last telemetry row
    let minutes = query_first(
        conn,
        "SELECT MIN(timestamp), MAX(timestamp) FROM telemetry WHERE session_id = @sid",
        &p! { "@sid" => session_id },
        |r| {
            if r.m_is_null(0)? || r.m_is_null(1)? {
                return Ok(None);
            }
            Ok(match (DateTime::try_parse(&r.m_string(0)?), DateTime::try_parse(&r.m_string(1)?)) {
                (Some(first), Some(last)) => Some(total_minutes(&last, &first).max(0.0) as f32),
                _ => None,
            })
        },
    )?;
    Ok(minutes.flatten().unwrap_or(0.0))
}

// ── Data Models ─────────────────────────────────────────────────────────────

#[derive(Debug, Clone, PartialEq)]
pub struct SessionAnalysis {
    pub session_id: i64,
    pub has_data: bool,

    // Session metadata
    pub track: String,
    pub car: String,
    pub session_type: String,
    pub game_name: String,
    pub started_at: String,
    pub ended_at: Option<String>,
    pub setup_brake_bias: f32,
    pub setup_wing_front: f32,
    pub setup_wing_rear: f32,
    pub fuel_capacity: f32,
    pub ambient_temp: f32,
    pub track_temp: f32,
    pub rain_density: f32,
    pub track_length: f32,
    pub total_frames: i64,

    // Lap times
    pub lap_times: Vec<LapTimeEntry>,
    pub valid_laps: Vec<LapTimeEntry>,
    pub best_lap_time: f32,
    pub worst_lap_time: f32,
    pub avg_lap_time: f32,
    pub lap_time_mad: f32,
    /// How many laps the consistency was measured over (within 2 % of the best, or 7 % with fewer than three).
    pub consistency_laps: i32,
    /// Standard deviation over the laps within 7 % of the best (the server's lap_consistency_std).
    pub lap_time_std: f32,
    pub consistency_rating: String,
    pub lap_time_trend: String,
    /// Second half minus first half of the comparable laps, in seconds; NaN with fewer than four.
    pub lap_time_trend_seconds: f32,
    pub lap_times_detail: Vec<LapDetail>,

    // Analysis results
    pub braking_analysis: Option<BrakingAnalysisResult>,
    pub throttle_analysis: Option<ThrottleAnalysisResult>,
    pub steering_analysis: Option<SteeringAnalysisResult>,
    pub g_force_analysis: Option<GForceAnalysisResult>,
    pub tyre_degradation: Option<TyreDegradationResult>,
    pub ride_height_analysis: Option<RideHeightAnalysisResult>,
    pub tyre_surface_analysis: Option<TyreSurfaceAnalysisResult>,
    pub driving_metrics: Option<DrivingMetricsResult>,
    pub sector_analysis: Option<SectorAnalysisResult>,
    pub corner_analysis: Option<CornerAnalysisResult>,

    // Safety & setup analysis (for RatingCalculator + SetupAdvisor)
    pub safety_metrics: Option<SafetyMetricsResult>,
    pub brake_temperatures: Option<BrakeTemperatureResult>,
    pub fuel_analysis: Option<FuelAnalysisResult>,
    pub duration_minutes: f32,

    // Setup data from session (for SetupAdvisor)
    pub setup_tyre_pressure_fl: f32,
    pub setup_tyre_pressure_fr: f32,
    pub setup_tyre_pressure_rl: f32,
    pub setup_tyre_pressure_rr: f32,
    pub setup_anti_lock: i32,
    pub setup_traction_control: i32,
    pub setup_ride_height_fl: f32,
    pub setup_ride_height_fr: f32,
    pub setup_ride_height_rl: f32,
    pub setup_ride_height_rr: f32,
}

impl Default for SessionAnalysis {
    fn default() -> Self {
        SessionAnalysis {
            session_id: 0,
            has_data: false,
            track: String::new(),
            car: String::new(),
            session_type: String::new(),
            game_name: String::new(),
            started_at: String::new(),
            ended_at: None,
            setup_brake_bias: 0.0,
            setup_wing_front: 0.0,
            setup_wing_rear: 0.0,
            fuel_capacity: 0.0,
            ambient_temp: 0.0,
            track_temp: 0.0,
            rain_density: 0.0,
            track_length: 0.0,
            total_frames: 0,
            lap_times: Vec::new(),
            valid_laps: Vec::new(),
            best_lap_time: 0.0,
            worst_lap_time: 0.0,
            avg_lap_time: 0.0,
            lap_time_mad: 0.0,
            consistency_laps: 0,
            lap_time_std: 0.0,
            consistency_rating: String::new(),
            lap_time_trend: String::new(),
            lap_time_trend_seconds: f32::NAN,
            lap_times_detail: Vec::new(),
            braking_analysis: None,
            throttle_analysis: None,
            steering_analysis: None,
            g_force_analysis: None,
            tyre_degradation: None,
            ride_height_analysis: None,
            tyre_surface_analysis: None,
            driving_metrics: None,
            sector_analysis: None,
            corner_analysis: None,
            safety_metrics: None,
            brake_temperatures: None,
            fuel_analysis: None,
            duration_minutes: 0.0,
            setup_tyre_pressure_fl: 0.0,
            setup_tyre_pressure_fr: 0.0,
            setup_tyre_pressure_rl: 0.0,
            setup_tyre_pressure_rr: 0.0,
            setup_anti_lock: 0,
            setup_traction_control: 0,
            setup_ride_height_fl: 0.0,
            setup_ride_height_fr: 0.0,
            setup_ride_height_rl: 0.0,
            setup_ride_height_rr: 0.0,
        }
    }
}

impl SessionAnalysis {
    pub fn trend_improving(&self) -> bool {
        self.lap_time_trend_seconds < -0.3
    }

    pub fn trend_deteriorating(&self) -> bool {
        self.lap_time_trend_seconds > 0.3
    }
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct LapTimeEntry {
    pub lap_number: i32,
    pub lap_time: f32,
    pub sector1: f32,
    pub sector2: f32,
    pub sector3: f32,
    pub valid: bool,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct LapDetail {
    pub lap: i32,
    pub time: f32,
    pub delta_to_best: f32,
    pub sector1: f32,
    pub sector2: f32,
    pub sector3: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct BrakingAnalysisResult {
    pub avg_brake_pressure: f32,
    pub max_brake_pressure: f32,
    pub trail_braking_ratio: f32,
    pub heavy_braking_pct: f32,
    pub medium_braking_pct: f32,
    pub light_braking_pct: f32,
    pub brake_throttle_overlap_pct: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct ThrottleAnalysisResult {
    pub full_throttle_pct: f32,
    pub partial_throttle_pct: f32,
    pub light_throttle_pct: f32,
    pub coasting_pct: f32,
    pub avg_throttle_when_accelerating: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SteeringAnalysisResult {
    pub max_steering_angle: f32,
    pub avg_steering_angle: f32,
    pub turning_right_pct: f32,
    pub turning_left_pct: f32,
    pub straight_pct: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct GForceAnalysisResult {
    pub max_lateral_g: f32,
    pub avg_lateral_g: f32,
    pub max_braking_g: f32,
    pub max_acceleration_g: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct TyreDegradationResult {
    pub per_lap_data: Vec<TyreLapData>,
    pub temp_trend: String,
    pub total_wear_fl: f32,
    pub total_wear_fr: f32,
    pub total_wear_rl: f32,
    pub total_wear_rr: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct TyreLapData {
    pub lap: i32,
    pub avg_temp_fl: f32,
    pub avg_temp_fr: f32,
    pub avg_temp_rl: f32,
    pub avg_temp_rr: f32,
    pub wear_fl: f32,
    pub wear_fr: f32,
    pub wear_rl: f32,
    pub wear_rr: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct RideHeightAnalysisResult {
    pub avg_fl_mm: f32,
    pub avg_fr_mm: f32,
    pub avg_rl_mm: f32,
    pub avg_rr_mm: f32,
    pub min_fl_mm: f32,
    pub min_fr_mm: f32,
    pub min_rl_mm: f32,
    pub min_rr_mm: f32,
    pub bottoming_pct: f32,
    pub rake_mm: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct TyreSurfaceAnalysisResult {
    pub wheels: Vec<WheelSurfaceData>,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct WheelSurfaceData {
    pub wheel: String,
    pub inner_temp: f32,
    pub center_temp: f32,
    pub outer_temp: f32,
    pub overall_temp: f32,
    pub pressure: f32,
    pub diagnosis: String,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct DrivingMetricsResult {
    pub full_throttle_pct: f32,
    pub coasting_pct: f32,
    pub braking_pct: f32,
    pub max_speed: f32,
    pub avg_speed: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SectorAnalysisResult {
    pub best_sector1: f32,
    pub avg_sector1: f32,
    pub best_sector2: f32,
    pub avg_sector2: f32,
    pub best_sector3: f32,
    pub avg_sector3: f32,
    pub theoretical_best: f32,
    pub time_loss_sector1: f32,
    pub time_loss_sector2: f32,
    pub time_loss_sector3: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct CornerAnalysisResult {
    pub corners: Vec<CornerData>,
    pub worst_corners: Vec<CornerData>,

    /// The session's fastest corners joined into one lap (CombinedLap, s); 0 when there is none worth showing.
    pub combined_lap_time: f32,
    /// How much that lap is under the session's best lap (s), and how many laps it is made of.
    pub combined_gain: f32,
    pub combined_laps: i32,
    /// The corner where the best lap leaves the most to it (0 for none) and how much (s).
    pub combined_most_corner: i32,
    pub combined_most_gain: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct CornerData {
    pub corner_number: i32,
    pub passes: i32,
    pub avg_entry_speed: f32,
    pub avg_apex_speed: f32,
    pub avg_exit_speed: f32,
    pub avg_min_speed: f32,
    pub best_apex_time: f32,
    pub avg_apex_time: f32,
    pub avg_brake_distance: f32,
    pub avg_brake_pressure: f32,
    pub avg_trail_braking: f32,
    pub avg_max_steering: f32,
    pub time_loss: f32,
    /// What Jack finds different from the best pass here (CornerDiagnosis), as the AI tool's differs_from_best.
    pub findings: Vec<FindingKind>,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SafetyMetricsResult {
    /// False for a game that reports neither the surface nor a crash state: offs and crashes are then unknown.
    pub surface_known: bool,
    /// Damage as a share 0..1 (AMS2, LMU); Assetto Corsa's raw damage points do not compare.
    pub damage_comparable: bool,
    pub off_track_pct: f32,
    pub off_track_events: i32,
    pub crash_count: i32,
    pub crashes_per_hour: f32,
    pub damage_total: f32,
    pub valid_laps_pct: f32,
}

impl Default for SafetyMetricsResult {
    fn default() -> Self {
        SafetyMetricsResult {
            surface_known: true,
            damage_comparable: true,
            off_track_pct: 0.0,
            off_track_events: 0,
            crash_count: 0,
            crashes_per_hour: 0.0,
            damage_total: 0.0,
            valid_laps_pct: 0.0,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct BrakeTemperatureResult {
    pub avg_fl: f32,
    pub avg_fr: f32,
    pub avg_rl: f32,
    pub avg_rr: f32,
    pub max_fl: f32,
    pub max_fr: f32,
    pub max_rl: f32,
    pub max_rr: f32,
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct FuelAnalysisResult {
    pub fuel_start: f32,
    pub fuel_end: f32,
    pub fuel_per_lap: f32,
    pub fuel_used_total: f32,
    pub is_wet: bool,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_copies_in_the_store_are_the_same() {
        assert_eq!(off_frame_sql(), crate::storage::memory::off_frame_sql());
        for (ids, gap) in [(vec![], 20), (vec![1, 2, 3, 30, 31, 100], 20), (vec![5, 46, 47, 200], 40)] {
            assert_eq!(count_events(&ids, gap), crate::storage::memory::count_events(&ids, gap));
        }
        assert_eq!(count_events(&[1, 2, 3, 30, 31, 100], 20), 3);
    }

    #[test]
    fn a_pressure_in_any_unit_is_bar() {
        assert_eq!(pressure_bar(170.0), 1.7);
        assert_eq!(pressure_bar(26.0), 26.0 * 0.068_947_6);
        assert_eq!(pressure_bar(1.9), 1.9);
    }
}
