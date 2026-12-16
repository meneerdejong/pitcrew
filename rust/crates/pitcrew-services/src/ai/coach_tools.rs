//! Port of `Ai/CoachTools.cs` (`CoachTools` and `LapClock`).
//!
//! PitCrew's knowledge as read-only tools for the AI coaches (Docs/PLAN-AI-COACHING.md, part 3): the AI asks for what
//! it needs instead of getting a wall of text, and every number it may say comes from here. The data is what the rule
//! coaches use: the session analysis (as the report), Jack's own corner replay (CoachReplay, with the circuit's corner
//! numbers, so the AI says the same corner as Jack and the track guide), Carlo's strategy, the race field and the
//! coaches' memory.
//!
//! Results are small JSON objects with the unit in the field name (speed_kmh, fuel_l, gap_s): the local database mixes
//! units (m/s, fuel 0..1, kPa or psi), so the conversion happens here and the model never sees a raw value. Everything
//! is read on read-only connections, so it runs next to the recorder, and from another process (the MCP server) as
//! well.
//!
//! Stand-ins (see [`super::host`]): the session analysis and the setup advice come through traits
//! (`crate::joins::analysis_users` gives the real ones). The corners are measured by the analysis module's
//! `SessionCorners::measure`. A tool's handler gives its JSON or the message of the exception the C# handler throws.

use std::collections::HashMap;
use std::sync::atomic::{AtomicI32, Ordering};
use std::sync::{Arc, Mutex};

use pitcrew_core::coaching::{
    CombinedLap, CornerDiagnosis, CornerFinding, CornerRun, FindingKind, TrackCornerMap, TrackGuides, TrackTurn,
};
use rusqlite::types::Value;
use rusqlite::Connection;

use super::calm_moments::{finding_unit, snake};
use super::codex_cli::McpLaunch;
use super::host::{AiHost, CoachLive, SessionAnalysis, SessionAnalyzer, SetupAdvisor};
use super::json::{Node, Obj};
use super::text::{local_seconds, local_ymd, prefix, round_away};
use super::tool::{AiTool, AiToolCall, ToolJson, ToolResult, ToolSchema, ToolSet};
use crate::analysis::SessionCorners;
use crate::storage::dotnet::{p, query, query_first, scalar, MdsRow, StoreResult};
use crate::storage::focus_point::FocusPoint;
use crate::storage::LocalTelemetryStore;

/// A live session's analysis is measured again after this long; a finished session's is kept.
const LIVE_CACHE_SECONDS: f64 = 20.0;
const MAX_LAPS: usize = 40;
const MAX_LINES: i32 = 15;

/// The clock: seconds since 1970 (the C#'s `DateTime.Now`).
pub type Clock = Arc<dyn Fn() -> f64 + Send + Sync>;

type Fail<T> = Result<T, String>;

/// Each coach gets the tools of his job. The track guide is Jack's knowledge (owner, 17 Oct 2026), so only he gets
/// it. Other drivers' names go only to Fred and Ed, who commentate the whole field; the others get positions and gaps.
const PERSONA_TOOLS: [(&str, &[&str]); 3] = [
    ("Jack", &["session_overview", "lap_list", "lap_compare", "corner_stats", "track_guide", "coach_memory", "coach_log", "driver_profile", "plan_next_session"]),
    ("Carlo", &["session_overview", "lap_list", "fuel_plan", "tyres_brakes", "setup_advice", "race_state", "coach_memory", "coach_log"]),
    ("Fred", &["session_overview", "lap_list", "race_state", "coach_memory", "coach_log", "driver_profile"]),
];

#[derive(Debug, Clone, PartialEq)]
struct TrackInfo {
    game: String,
    track: String,
    variation: String,
    length: f32,
}

/// Jack's corner map and every pass of every corner in the session, measured as he measures them.
struct CornerSet {
    info: TrackInfo,
    map: TrackCornerMap,
    runs: Vec<CornerRun>,
    guide_corners: HashMap<i32, i32>,
    /// The session's fastest corners as one lap, and the corner where the best lap leaves the most to it.
    combined: Option<CombinedLap>,
    combined_most: Option<(TrackTurn, f32)>,
}

/// One timed lap. `run`: 1, or the run within the session when its lap count started again.
#[derive(Debug, Clone, Copy, PartialEq)]
struct LapRow {
    lap: i32,
    time: f32,
    s1: f32,
    s2: f32,
    s3: f32,
    valid: bool,
    run: i32,
}

struct Inner {
    store: Arc<LocalTelemetryStore>,
    live: Option<Arc<dyn CoachLive>>,
    analyzer: Arc<dyn SessionAnalyzer>,
    advisor: Arc<dyn SetupAdvisor>,
    host: Arc<dyn AiHost>,
    clock: Clock,
    session_id: AtomicI32,
    analyses: Mutex<HashMap<(String, i32, String), (f64, Arc<SessionAnalysis>)>>,
    corners: Mutex<HashMap<(String, i32), (f64, Option<Arc<CornerSet>>)>>,
}

pub struct CoachTools {
    inner: Arc<Inner>,
    all: Vec<AiTool>,
    with_names: Vec<AiTool>,
}

fn store_error<T>(result: StoreResult<T>) -> Fail<T> {
    result.map_err(|e| e.message())
}

// ── Helpers ─────────────────────────────────────────────────────────────────────────────────

fn int_arg(args: &Node, name: &str) -> Option<i32> {
    match args.get(name)? {
        number @ Node::Number(_) => number.as_i32().or_else(|| number.as_f64().map(|d| d.round_ties_even() as i32)),
        Node::String(text) => text.trim().parse::<i32>().ok(),
        _ => None,
    }
}

fn str_arg(args: &Node, name: &str) -> Option<String> {
    match args.get(name)? {
        Node::String(text) => Some(text.clone()),
        Node::Number(raw) => Some(raw.clone()),
        _ => None,
    }
}

fn round(value: f32, digits: i32) -> Option<f64> {
    value.is_finite().then(|| round_away(f64::from(value), digits))
}

/// A value the game reports as 0 when it doesn't know it (temperatures, lengths, times).
fn positive(value: f32, digits: i32) -> Option<f64> {
    if value > 0.0 {
        round(value, digits)
    } else {
        None
    }
}

fn four(values: [f32; 4], digits: i32) -> Node {
    if values.iter().all(|v| *v <= 0.0) {
        Node::Null
    } else {
        Node::Array(values.iter().map(|v| Node::from(round(*v, digits))).collect())
    }
}

fn lap_time(seconds: f32) -> Option<String> {
    (seconds > 0.0 && seconds.is_finite()).then(|| super::text::lap_time(seconds))
}

fn median(values: impl IntoIterator<Item = f32>) -> f32 {
    let mut sorted: Vec<f32> = values.into_iter().collect();
    sorted.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    match sorted.len() {
        0 => f32::NAN,
        n if n % 2 == 1 => sorted[n / 2],
        n => (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0,
    }
}

fn median_of(runs: &[&CornerRun], value: impl Fn(&CornerRun) -> Option<f32>, digits: i32) -> Option<f64> {
    let values: Vec<f32> = runs.iter().filter_map(|r| value(r)).collect();
    if values.is_empty() {
        None
    } else {
        round(median(values), digits)
    }
}

/// The first of the smallest (`OrderBy(...).FirstOrDefault()`).
fn first_min<'a, T>(items: impl IntoIterator<Item = &'a T>, key: impl Fn(&T) -> f32) -> Option<&'a T> {
    items.into_iter().min_by(|a, b| key(a).partial_cmp(&key(b)).unwrap_or(std::cmp::Ordering::Equal))
}

fn runs_of(laps: &[LapRow]) -> i32 {
    laps.last().map_or(0, |l| l.run)
}

fn best_valid(laps: &[LapRow], except: Option<&LapRow>) -> Option<LapRow> {
    first_min(laps.iter().filter(|l| l.valid && Some(*l) != except), |l| l.time).copied()
}

fn lap_range(laps: &[LapRow], run: i32) -> String {
    let in_run: Vec<&LapRow> = laps.iter().filter(|l| l.run == run).collect();
    match (in_run.first(), in_run.last()) {
        (Some(first), Some(last)) => format!("{}-{}{}", first.lap, last.lap, if runs_of(laps) > 1 { format!(" in run {run}") } else { String::new() }),
        _ => "none".to_string(),
    }
}

/// Each corner's stretch of the lap: from where its time window starts (its braking zone) to where the next one's
/// starts. The bit from the line to the first corner is corner 0.
fn segments(map: &TrackCornerMap, length: f32) -> Vec<(i32, f32, f32)> {
    let mut turns: Vec<&TrackTurn> = map.turns.iter().collect();
    turns.sort_by(|a, b| a.segment_start.partial_cmp(&b.segment_start).unwrap_or(std::cmp::Ordering::Equal));
    let mut result = Vec::new();
    if turns[0].segment_start > 1.0 {
        result.push((0, 0.0, turns[0].segment_start));
    }
    for (i, turn) in turns.iter().enumerate() {
        result.push((turn.number, turn.segment_start, turns.get(i + 1).map_or(length, |next| next.segment_start)));
    }
    result
}

fn time_lost(set: &CornerSet, turn: &TrackTurn) -> Option<f32> {
    let valid: Vec<&CornerRun> = set.runs.iter().filter(|r| r.turn_number == turn.number && r.valid()).collect();
    if valid.len() < 2 {
        return None;
    }
    Some(median(valid.iter().map(|r| r.tech_time())) - valid.iter().map(|r| r.tech_time()).fold(f32::INFINITY, f32::min))
}

fn pass(run: &CornerRun, turn: &TrackTurn, map: &TrackCornerMap) -> Node {
    Obj::new()
        .opt("brake_m_before_apex", run.brake_point.and_then(|bp| round(map.delta(bp, turn.apex), 0)))
        .opt("peak_brake_pct", if run.braked() { round(run.peak_brake * 100.0, 0) } else { None })
        .opt("entry_kmh", round(run.entry_speed * 3.6, 0))
        .opt("min_speed_kmh", round(run.min_speed_kph(), 0))
        .opt("exit_kmh", round(run.exit_speed * 3.6, 0))
        .opt("gear", (run.apex_gear > 0).then_some(run.apex_gear))
        .opt("throttle_on_m_after_apex", run.throttle_on.and_then(|on| round(map.delta(turn.apex, on), 0)))
        .done()
}

fn kind_name(kind: FindingKind) -> String {
    snake(&format!("{kind:?}"))
}

/// One corner as the tool gives it. Null values are left out (the C#'s `Compact`).
fn turn_node(set: &CornerSet, turn: &TrackTurn, full: bool) -> Node {
    let passes: Vec<&CornerRun> = set.runs.iter().filter(|r| r.turn_number == turn.number).collect();
    let valid: Vec<&CornerRun> = passes.iter().copied().filter(|r| r.valid()).collect();
    let mut result = Obj::new()
        .put("corner", turn.number)
        .opt("name", turn.name.as_deref())
        .put("direction", if turn.left { "left" } else { "right" })
        .opt("angle_deg", round(turn.angle_deg.abs(), 0))
        .put("passes", passes.len() as i64)
        .put("clean_passes", valid.len() as i64);
    // Jack never measures against a pass made in another car's tow
    let best = first_min(valid.iter().filter(|r| !r.towed), |r| r.tech_time()).or_else(|| first_min(valid.iter(), |r| r.tech_time())).copied();
    let Some(best) = best else { return result.done() };

    let typical = median(valid.iter().map(|r| r.tech_time()));
    result = result
        .opt("best_s", round(best.tech_time(), 2))
        .opt("typical_s", round(typical, 2))
        .opt("time_lost_s", if valid.len() >= 2 { round(typical - best.tech_time(), 2) } else { None });

    let mut recent: Vec<&CornerRun> = valid.iter().copied().filter(|r| !std::ptr::eq(*r, best)).collect();
    recent.sort_by(|a, b| b.lap.cmp(&a.lap));
    recent.truncate(5);
    let findings: Vec<CornerFinding> = if recent.is_empty() {
        Vec::new()
    } else {
        CornerDiagnosis::diagnose(&recent, best, turn, &set.map).into_iter().filter(|f| f.score >= 1.0).take(if full { 3 } else { 2 }).collect()
    };

    if !full {
        if !findings.is_empty() {
            result = result.put("differs_from_best", Node::Array(findings.iter().map(|f| Node::from(kind_name(f.kind))).collect()));
        }
        return result.done();
    }

    result = result.put("best_pass", pass(best, turn, &set.map)).put(
        "typical_pass",
        Obj::new()
            .opt("brake_m_before_apex", median_of(&valid, |r| r.brake_point.map(|bp| set.map.delta(bp, turn.apex)), 0))
            .opt("entry_kmh", median_of(&valid, |r| Some(r.entry_speed * 3.6), 0))
            .opt("min_speed_kmh", median_of(&valid, |r| Some(r.min_speed_kph()), 0))
            .opt("exit_kmh", median_of(&valid, |r| Some(r.exit_speed * 3.6), 0))
            .opt("throttle_on_m_after_apex", median_of(&valid, |r| r.throttle_on.map(|on| set.map.delta(turn.apex, on)), 0)),
    );
    let differs = findings
        .iter()
        .map(|f| {
            Obj::new()
                .put("kind", kind_name(f.kind))
                .opt("difference", round(f.value, 1))
                .opt("best", if f.reference != 0.0 { round(f.reference, 1) } else { None })
                .put("unit", finding_unit(f.kind))
                .done()
        })
        .collect();
    result = result.put("differs_from_best", Node::Array(differs));
    let mut not_counted: Vec<(String, Node)> = Vec::new();
    let mut counts: Vec<(String, i64)> = Vec::new();
    for run in passes.iter().filter(|r| !r.valid()) {
        let reason = run.invalid_reason().unwrap_or_else(|| "other".to_string());
        match counts.iter_mut().find(|(r, _)| *r == reason) {
            Some(entry) => entry.1 += 1,
            None => counts.push((reason, 1)),
        }
    }
    not_counted.extend(counts.into_iter().map(|(reason, n)| (reason, Node::from(n))));
    if !not_counted.is_empty() {
        result = result.put("not_counted", Node::Object(not_counted));
    }
    if let Some(note) = set.guide_corners.get(&turn.number).and_then(|guide| TrackGuides::corner_context_for(&set.info.track, &set.info.variation, *guide)) {
        result = result.put("track_guide", note);
    }
    result.done()
}

/// Carlo's setup step as stored, "Param|Axle|Direction|Symptom" (SetupChange).
fn setup_step(step: Option<&str>) -> Node {
    let Some(step) = step.filter(|s| !s.is_empty()) else { return Node::Null };
    let parts: Vec<&str> = step.split('|').collect();
    Obj::new()
        .opt("setting", parts.first().copied())
        .opt("axle", parts.get(1).copied().filter(|a| !a.is_empty()))
        .opt("direction", parts.get(2).copied())
        .opt("symptom", parts.get(3).copied().filter(|s| !s.is_empty()))
        .done()
}

impl Inner {
    fn now(&self) -> f64 {
        (self.clock)()
    }

    fn open(&self) -> Fail<Connection> {
        store_error(self.store.create_read_connection())
    }

    fn live_session(&self) -> i32 {
        self.live.as_ref().map_or(0, |l| l.session_id())
    }

    fn is_live(&self, session_id: i32) -> bool {
        let live = self.live_session();
        live > 0 && live == session_id
    }

    /// The session the tools talk about: the one given, the one set, the live one, or the latest with timed laps.
    fn session(&self, fixed_session: i32) -> Fail<i32> {
        if fixed_session > 0 {
            return Ok(fixed_session);
        }
        let set = self.session_id.load(Ordering::SeqCst);
        if set > 0 {
            return Ok(set);
        }
        if self.live_session() > 0 {
            return Ok(self.live_session());
        }
        let conn = self.open()?;
        match store_error(scalar(&conn, "SELECT MAX(session_id) FROM lap_times WHERE lap_time > 0", &p! {}))? {
            Some(Value::Integer(id)) if id > 0 => Ok(id as i32),
            _ => Err("no session with timed laps yet".to_string()),
        }
    }

    fn analysis(&self, session_id: i32) -> Fail<Arc<SessionAnalysis>> {
        // Keyed by database and language: a login opens another driver's database with the same session ids, and the
        // analysis holds texts in the language it was made in (wheel labels, tyre diagnoses)
        let key = (self.store.get_database_path(), session_id, self.host.language());
        let mut analyses = self.analyses.lock().unwrap_or_else(|e| e.into_inner());
        if let Some((at, cached)) = analyses.get(&key) {
            if !self.is_live(session_id) || self.now() - at < LIVE_CACHE_SECONDS {
                return Ok(cached.clone());
            }
        }
        let analysis = self.analyzer.analyze_session(session_id)?;
        if !analysis.has_data {
            return Err(format!("session {session_id} has no recorded data"));
        }
        let analysis = Arc::new(analysis);
        analyses.insert(key, (self.now(), analysis.clone()));
        Ok(analysis)
    }

    fn track(&self, session_id: i32) -> Fail<TrackInfo> {
        match self.store.get_session_track_info(session_id) {
            Some((game, track, variation, length)) => Ok(TrackInfo { game, track, variation, length }),
            None => Err(format!("session {session_id} not found")),
        }
    }

    fn map(&self, info: &TrackInfo) -> Option<TrackCornerMap> {
        self.store
            .load_coach_track_map(&info.game, &info.track, &info.variation)
            .or_else(|| self.store.load_coach_track_map_same_length(&info.game, &info.track, &info.variation, info.length))
    }

    fn corners(&self, session_id: i32) -> Fail<Option<Arc<CornerSet>>> {
        let key = (self.store.get_database_path(), session_id);
        let mut corners = self.corners.lock().unwrap_or_else(|e| e.into_inner());
        if let Some((at, cached)) = corners.get(&key) {
            if !self.is_live(session_id) || self.now() - at < LIVE_CACHE_SECONDS {
                return Ok(cached.clone());
            }
        }
        let info = self.track(session_id)?;
        // Measured as the write-up measures them: the analysis module's own `SessionCorners::measure`, so the same
        // corners and time lost everywhere
        let set = SessionCorners::measure(&self.store, session_id).map(|measured| {
            // The corner of the piece where the best lap leaves the most to the combined lap, and how much
            let combined_most = measured.combined_most().map(|(turn, gain)| (turn.clone(), gain));
            let guide_corners = TrackGuides::align_turns(&info.track, &info.variation, &measured.map.turns, measured.map.track_length);
            Arc::new(CornerSet { info: info.clone(), map: measured.map, runs: measured.runs, guide_corners, combined: measured.combined, combined_most })
        });
        corners.insert(key, (self.now(), set.clone()));
        Ok(set)
    }

    // ── Laps ────────────────────────────────────────────────────────────────────────────────

    /// The session's timed laps in the order they were driven. A lap saved twice keeps its last row. Before sessions
    /// were split at a new event (25 Sep 2026), one session could hold two races whose lap numbers both start at 1
    /// (Donington 288: laps 1-10, then 1-21): when the number goes back, a new run starts, so no lap hides another.
    fn laps(&self, session_id: i32) -> Fail<Vec<LapRow>> {
        let mut laps: Vec<LapRow> = Vec::new();
        let conn = self.open()?;
        let mut run = 1;
        store_error(query(
            &conn,
            "SELECT lap_number, lap_time, IFNULL(sector1, 0), IFNULL(sector2, 0), IFNULL(sector3, 0), IFNULL(valid, 1)
                            FROM lap_times WHERE session_id = $s AND lap_time > 0 ORDER BY id",
            &p! { "$s" => session_id },
            |r| {
                let number = r.m_int32(0)?;
                if laps.last().is_some_and(|last| number < last.lap) {
                    run += 1;
                }
                let lap = LapRow { lap: number, time: r.m_double(1)? as f32, s1: r.m_double(2)? as f32, s2: r.m_double(3)? as f32, s3: r.m_double(4)? as f32, valid: r.m_int32(5)? != 0, run };
                match laps.last_mut() {
                    Some(last) if last.lap == number => *last = lap,
                    _ => laps.push(lap),
                }
                Ok(())
            },
        ))?;
        Ok(laps)
    }

    /// The laps that went through the pit lane (out laps and in laps), numbered as in the laps table. The game marks
    /// them valid, so without this the model explains a pit stop as a slow corner (Donington 286: lap 10, 18 s lost
    /// "in T12", the pit entry). Older sessions keep only their fastest lap's telemetry: for them it is unknown, not
    /// "no".
    fn pit_laps(&self, session_id: i32, lap_rows: &[LapRow]) -> Fail<Vec<i32>> {
        let mut laps = Vec::new();
        // With two runs in one session the telemetry's lap numbers overlap: which run went through the pits is unknown
        if runs_of(lap_rows) > 1 {
            return Ok(laps);
        }
        let conn = self.open()?;
        store_error(query(
            &conn,
            "SELECT DISTINCT lap FROM telemetry WHERE session_id = $s AND IFNULL(pit_mode, 0) != 0",
            &p! { "$s" => session_id },
            |r| {
                if !r.m_is_null(0)? {
                    laps.push(r.m_int32(0)?.wrapping_add(1));
                }
                Ok(())
            },
        ))?;
        Ok(laps)
    }

    fn session_overview(&self, sid: i32) -> Fail<Node> {
        let a = self.analysis(sid)?;
        let laps = self.laps(sid)?;
        let safety = a.safety_metrics.as_ref().filter(|s| s.surface_known);
        Ok(Obj::new()
            .put("session_id", sid)
            .put("live", self.is_live(sid))
            .put("game", a.game_name.as_str())
            .put("track", a.track.as_str())
            .put("car", a.car.as_str())
            .put("session_type", a.session_type.as_str())
            .put("started", a.started_at.as_str())
            .opt("duration_min", positive(a.duration_minutes, 0))
            .opt("track_length_m", positive(a.track_length, 0))
            .put("laps", laps.len() as i64)
            .put("valid_laps", laps.iter().filter(|l| l.valid).count() as i64)
            .opt("runs", (runs_of(&laps) > 1).then(|| runs_of(&laps)))
            .opt("best_lap", lap_time(a.best_lap_time))
            .opt("best_lap_s", positive(a.best_lap_time, 3))
            .opt("average_lap_s", positive(a.avg_lap_time, 3))
            .opt(
                "consistency",
                (a.consistency_laps > 0)
                    .then(|| Obj::new().put("rating", a.consistency_rating.as_str()).put("over_laps", a.consistency_laps).opt("spread_s", round(a.lap_time_std, 3)).done()),
            )
            // Second half of the comparable laps minus the first half: negative = getting faster
            .opt("trend_s", round(a.lap_time_trend_seconds, 2))
            .put("weather", Obj::new().opt("air_c", positive(a.ambient_temp, 0)).opt("track_c", positive(a.track_temp, 0)).put("wet", a.rain_density > 0.05))
            .opt("offs", safety.map(|s| s.off_track_events))
            .opt("crashes", safety.map(|s| s.crash_count))
            .done())
    }

    fn lap_list(&self, sid: i32) -> Fail<Node> {
        let laps = self.laps(sid)?;
        if laps.is_empty() {
            return Err(format!("session {sid} has no timed laps"));
        }
        let best = best_valid(&laps, None);
        let best_of = |sector: fn(&LapRow) -> f32| laps.iter().filter(|l| l.valid).map(sector).filter(|s| *s > 0.0).fold(None, |m: Option<f32>, s| Some(m.map_or(s, |m| m.min(s)))).unwrap_or(0.0);
        let best_sectors = [best_of(|l| l.s1), best_of(|l| l.s2), best_of(|l| l.s3)];
        let shown = &laps[laps.len().saturating_sub(MAX_LAPS)..];
        let pit = self.pit_laps(sid, &laps)?;
        let runs = runs_of(&laps) > 1;
        let all_sectors = best_sectors.iter().all(|s| *s > 0.0);
        // `Enumerable.Sum` of floats adds them up as doubles
        let theoretical = best_sectors.iter().map(|s| f64::from(*s)).sum::<f64>() as f32;
        Ok(Obj::new()
            .put("session_id", sid)
            .opt(
                "runs_note",
                runs.then(|| format!("this session holds {} runs whose lap numbers each start at 1: a lap is its run and its number", runs_of(&laps))),
            )
            .put(
                "laps",
                Node::Array(
                    shown
                        .iter()
                        .map(|l| {
                            Obj::new()
                                .opt("run", runs.then_some(l.run))
                                .put("lap", l.lap)
                                .opt("time", lap_time(l.time))
                                .opt("time_s", round(l.time, 3))
                                .opt("s1_s", positive(l.s1, 3))
                                .opt("s2_s", positive(l.s2, 3))
                                .opt("s3_s", positive(l.s3, 3))
                                .put("valid", l.valid)
                                .opt("pit_lane", pit.contains(&l.lap).then_some(true))
                                .opt("to_best_s", best.filter(|_| l.valid).and_then(|b| round(l.time - b.time, 3)))
                                .done()
                        })
                        .collect(),
                ),
            )
            .opt("earlier_laps_left_out", (laps.len() > shown.len()).then(|| (laps.len() - shown.len()) as i64))
            .opt("best_lap", best.map(|b| b.lap))
            .opt("best_lap_run", best.filter(|_| runs).map(|b| b.run))
            .opt("best_lap_s", best.and_then(|b| round(b.time, 3)))
            .opt("best_sectors_s", if all_sectors { Node::Array(best_sectors.iter().map(|s| Node::from(round(*s, 3))).collect()) } else { Node::Null })
            .opt("theoretical_best_s", if all_sectors { round(theoretical, 3) } else { None })
            .done())
    }

    fn lap_compare(&self, args: &Node, sid: i32) -> Fail<Node> {
        let laps = self.laps(sid)?;
        let runs = runs_of(&laps);
        let lap_number = int_arg(args, "lap").ok_or("'lap' is required")?;
        let run = int_arg(args, "run").unwrap_or(runs).clamp(1, runs.max(1));
        let lap = *laps
            .iter()
            .find(|l| l.lap == lap_number && l.run == run)
            .ok_or_else(|| format!("no timed lap {lap_number} in this session (laps: {})", lap_range(&laps, run)))?;

        let against = str_arg(args, "against").unwrap_or_else(|| "best".to_string()).trim().to_lowercase();
        let other: LapRow = match against.as_str() {
            "best" => {
                let except = (best_valid(&laps, None) == Some(lap)).then_some(&lap);
                best_valid(&laps, except).ok_or("no other valid lap to compare with")?
            }
            "previous" => *laps.iter().take_while(|l| **l != lap).filter(|l| l.run == run).last().ok_or_else(|| format!("lap {} is the first timed lap", lap.lap))?,
            text => match text.parse::<i32>() {
                Ok(n) => *laps
                    .iter()
                    .find(|l| l.lap == n && l.run == run)
                    .ok_or_else(|| format!("no timed lap {n} in this session (laps: {})", lap_range(&laps, run)))?,
                Err(_) => return Err("'against' must be 'best', 'previous' or a lap number".to_string()),
            },
        };

        let mut sectors = Vec::new();
        let (a, b) = ([lap.s1, lap.s2, lap.s3], [other.s1, other.s2, other.s3]);
        for i in 0..3 {
            if a[i] > 0.0 && b[i] > 0.0 {
                sectors.push(
                    Obj::new().put("sector", i as i32 + 1).opt("lap_s", round(a[i], 3)).opt("against_s", round(b[i], 3)).opt("delta_s", round(a[i] - b[i], 3)).done(),
                );
            }
        }

        // Per corner: the time from one corner's start to the next one's, read from the recorded lap (the laps
        // table's lap N is the telemetry's lap N-1). Kept for every lap for 30 days, then only the session's fastest.
        let mut corners = Node::Null;
        let mut missing: Option<String> = None;
        let info = self.track(sid)?;
        match self.map(&info).filter(|m| !m.turns.is_empty()) {
            None => missing = Some("no corner map for this track yet".to_string()),
            Some(_) if runs > 1 => {
                missing = Some("this session holds more than one run with the same lap numbers, so the recording can't tell its laps apart".to_string());
            }
            Some(map) => {
                let length = if info.length > 0.0 { info.length } else { map.track_length };
                let trace_a = LapClock::read(self, sid, lap.lap - 1, lap.time, length)?;
                let trace_b = LapClock::read(self, sid, other.lap - 1, other.time, length)?;
                match (&trace_a, &trace_b) {
                    (Some(a), Some(b)) => {
                        corners = Node::Array(
                            segments(&map, length)
                                .into_iter()
                                .map(|(corner, from, to)| {
                                    Obj::new()
                                        .opt("corner", (corner != 0).then_some(corner))
                                        .opt("from_line", (corner == 0).then_some(true))
                                        .opt("delta_s", round(a.between(from, to) - b.between(from, to), 2))
                                        .done()
                                })
                                .collect(),
                        );
                    }
                    _ => missing = Some(format!("the recording of lap {} is not complete or no longer kept", if trace_a.is_none() { lap.lap } else { other.lap })),
                }
            }
        }

        let pit = self.pit_laps(sid, &laps)?;
        let lap_node = |l: &LapRow| {
            Obj::new()
                .opt("run", (runs > 1).then_some(l.run))
                .put("lap", l.lap)
                .opt("time", lap_time(l.time))
                .opt("time_s", round(l.time, 3))
                .put("valid", l.valid)
                .opt("pit_lane", pit.contains(&l.lap).then_some(true))
                .done()
        };
        Ok(Obj::new()
            .put("session_id", sid)
            .put("lap", lap_node(&lap))
            .put("against", lap_node(&other))
            .opt("delta_s", round(lap.time - other.time, 3))
            .put("sectors", Node::Array(sectors))
            .opt("corners", corners)
            .opt("corner_detail_missing", missing)
            .done())
    }

    // ── Corners ─────────────────────────────────────────────────────────────────────────────

    fn corner_stats(&self, args: &Node, sid: i32) -> Fail<Node> {
        let set = self.corners(sid)?.ok_or("no corner map for this track yet: Jack builds one from the first clean laps")?;
        let numbers = || set.map.turns.iter().map(|t| t.number.to_string()).collect::<Vec<_>>().join(", ");
        if let Some(number) = int_arg(args, "corner") {
            let turn = set.map.turns.iter().find(|t| t.number == number).ok_or_else(|| format!("no corner {number} on this map; corners are {}", numbers()))?;
            return Ok(Obj::new().put("session_id", sid).put("track", set.info.track.as_str()).put("corner", turn_node(&set, turn, true)).done());
        }

        let mut all: Vec<(&TrackTurn, Option<f32>)> = set.map.turns.iter().map(|t| (t, time_lost(&set, t))).collect();
        let count = all.len();
        // Time lost: the typical clean pass against the driver's own best one this session
        all.sort_by(|a, b| b.1.unwrap_or(-1.0).partial_cmp(&a.1.unwrap_or(-1.0)).unwrap_or(std::cmp::Ordering::Equal));
        // The driver's own fastest corners of this session joined into one lap (CombinedLap): what his laps already
        // show is possible. Left out with fewer than three laps.
        let together = set.combined.as_ref().filter(|c| c.laps >= 3).map(|together| {
            Obj::new()
                .opt("lap", lap_time(together.lap_time))
                .opt("lap_s", round(together.lap_time, 3))
                .opt("best_lap_s", round(together.best_lap_time(), 3))
                .opt("gain_s", round(together.gain(), 3))
                .put("made_of_laps", together.laps_used() as i64)
                .opt("most_in_corner", set.combined_most.as_ref().map(|m| m.0.number))
                .opt("most_in_corner_s", set.combined_most.as_ref().and_then(|m| round(m.1, 3)))
                .opt("thin", together.thin().then_some(true))
                .done()
        });
        Ok(Obj::new()
            .put("session_id", sid)
            .put("track", set.info.track.as_str())
            .put("corners_on_map", count as i64)
            .put("corners", Node::Array(all.iter().take(10).map(|(turn, _)| turn_node(&set, turn, false)).collect()))
            .opt("best_corners_together", together)
            .done())
    }

    fn track_guide(&self, args: &Node, sid: i32) -> Fail<Node> {
        let info = self.track(sid)?;
        if let Some(corner) = int_arg(args, "corner") {
            // The guide is matched to the map's corners by shape (TrackGuides.AlignTurns). A corner it can't match
            // gets no note: nothing from the guide rather than another corner's note, as Jack does. Without a map the
            // number is all there is.
            let guide_corner = match self.map(&info) {
                Some(map) => TrackGuides::align_turns(&info.track, &info.variation, &map.turns, map.track_length).get(&corner).copied(),
                None => Some(corner),
            };
            let note = guide_corner
                .and_then(|c| TrackGuides::corner_context_for(&info.track, &info.variation, c))
                .map(|n| n.replace("\r\n", "\n"))
                .ok_or_else(|| format!("the guide has no note it can match to corner {corner}"))?;
            return Ok(Obj::new().put("track", info.track.as_str()).put("corner", corner).put("note", note).done());
        }
        let guide = TrackGuides::context_for(&info.track, &info.variation).map(|g| g.replace("\r\n", "\n")).ok_or("PitCrew has no guide for this track yet")?;
        Ok(Obj::new().put("track", info.track.as_str()).put("guide", guide).done())
    }

    // ── Car ─────────────────────────────────────────────────────────────────────────────────

    fn fuel_plan(&self, sid: i32) -> Fail<Node> {
        if let Some(s) = self.live.as_ref().filter(|_| self.is_live(sid)).and_then(|l| l.strategy()) {
            let plan = s.result.as_ref();
            // Before a race starts (a practice, the grid) Carlo's plan is for the race ahead: its "laps to go" are the
            // race's, not this session's (carlo-sim 401 --tools: a practice said "lap 0, 21 to go")
            let before_race = plan.is_some_and(|p| p.pre_race);
            let stops = plan.map(|plan| {
                Node::Array(
                    plan.stops
                        .iter()
                        .map(|p| {
                            Obj::new()
                                .put("lap", p.lap)
                                .opt("fuel_to_add_l", round(p.fuel_to_add, 1))
                                .opt("fuel_on_arrival_l", round(p.fuel_on_arrival, 1))
                                .put("change_tyres", p.change_tyres)
                                .opt("compound", p.change_tyres.then(|| p.compound.name()))
                                .put("reason", p.reason.to_string())
                                .done()
                        })
                        .collect(),
                )
            });
            return Ok(Obj::new()
                .put("live", true)
                .opt("race_not_started", before_race.then_some(true))
                .opt("lap", (!(before_race || s.now_lap <= 0)).then_some(s.now_lap))
                .opt("total_laps", positive(s.total_laps, 1))
                // 0 at the start of a session means not read yet, not an empty tank
                .opt("fuel_now_l", positive(s.fuel_now, 1))
                .opt("litres_per_lap", positive(s.litres_per_lap, 2))
                .opt("litres_per_lap_from", (!s.fuel_source.is_empty()).then(|| s.fuel_source.as_str()))
                .opt("laps_of_fuel", if s.litres_per_lap > 0.0 { round(s.fuel_now / s.litres_per_lap, 1) } else { None })
                .opt("laps_to_go", plan.and_then(|p| positive(p.laps_to_go, 1)))
                .opt("litres_to_finish", plan.and_then(|p| positive(p.litres_to_finish, 1)))
                .opt("margin_at_flag_l", plan.and_then(|p| round(p.margin_at_flag, 1)))
                .opt("save_per_lap_l", plan.and_then(|p| positive(p.fuel_save_per_lap, 2)))
                .opt("pit_loss_s", positive(s.pit_loss, 0))
                .opt("stops", stops)
                .done());
        }

        let analysis = self.analysis(sid)?;
        let Some(fuel) = analysis.fuel_analysis.as_ref().filter(|f| f.fuel_start > 0.0) else {
            return Ok(Obj::new().put("live", false).put("note", "no fuel data for this session").done());
        };
        // Start minus end is only what was used when nothing went in on the way (Donington 286: 1.9 L "used" over ten
        // laps at 2.3 L a lap, after a stop)
        let laps = analysis.lap_count;
        let refuelled = fuel.fuel_per_lap > 0.0 && laps >= 2 && fuel.fuel_used_total < fuel.fuel_per_lap * (laps - 1) as f32 * 0.8;
        Ok(Obj::new()
            .put("live", false)
            .opt("fuel_start_l", round(fuel.fuel_start, 1))
            .opt("fuel_end_l", round(fuel.fuel_end, 1))
            .opt("used_l", if refuelled { None } else { positive(fuel.fuel_used_total, 1) })
            .opt("refuelled", refuelled.then_some(true))
            .opt("litres_per_lap", positive(fuel.fuel_per_lap, 2))
            .done())
    }

    fn tyres_brakes(&self, sid: i32) -> Fail<Node> {
        let a = self.analysis(sid)?;
        let tyres = a.tyre_degradation.as_ref();
        let per_lap = tyres.map(|t| {
            Node::Array(
                t.per_lap_data[t.per_lap_data.len().saturating_sub(8)..]
                    .iter()
                    .map(|l| Obj::new().put("lap", l.lap).opt("temp_c", four(l.avg_temp, 0)).opt("worn_pct", four(l.wear.map(|w| w * 100.0), 1)).done())
                    .collect(),
            )
        });
        let surface = a.tyre_surface_analysis.as_ref().map(|wheels| {
            Node::Array(
                wheels
                    .iter()
                    .map(|w| {
                        Obj::new()
                            .put("wheel", w.wheel.as_str())
                            .opt("inner_c", positive(w.inner_temp, 0))
                            .opt("centre_c", positive(w.center_temp, 0))
                            .opt("outer_c", positive(w.outer_temp, 0))
                            .opt("pressure_bar", positive(w.pressure, 2))
                            .opt("suggests", (!w.diagnosis.is_empty()).then(|| w.diagnosis.as_str()))
                            .done()
                    })
                    .collect(),
            )
        });
        let brakes = a.brake_temperatures.as_ref().filter(|b| b.max[0] > 0.0).map(|b| Obj::new().opt("average_c", four(b.avg, 0)).opt("max_c", four(b.max, 0)).done());
        let ride = a
            .ride_height_analysis
            .as_ref()
            .filter(|r| r.avg_fl_mm > 0.0)
            .map(|r| Obj::new().opt("bottoming_pct", round(r.bottoming_pct, 1)).opt("lowest_mm", four(r.min_mm, 0)).opt("rake_mm", round(r.rake_mm, 0)).done());
        Ok(Obj::new()
            .put("session_id", sid)
            .put("wheel_order", "FL, FR, RL, RR")
            .opt("tyres_per_lap", per_lap)
            .opt("wear_this_session_pct", tyres.map_or(Node::Null, |t| four(t.total_wear, 1)))
            .opt("temperature_trend", tyres.filter(|t| !t.temp_trend.is_empty()).map(|t| t.temp_trend.as_str()))
            .opt("tyre_surface", surface)
            .opt("brakes", brakes)
            .opt("ride_height", ride)
            .done())
    }

    fn setup_advice(&self, sid: i32) -> Fail<Node> {
        let a = self.analysis(sid)?;
        let advice = self.advisor.diagnose(sid, &a);
        // Only the setup values whose meaning is the same in every game. Brake bias is not one of them: Le Mans
        // Ultimate stores the rear share, Assetto Corsa the front, and AMS2's ratio isn't known for sure (0.40 on a
        // GT3 at Donington, where 40 % front would be odd), so the model could tell the driver the wrong end of the
        // car.
        let recommendations = advice
            .priority_recommendations
            .iter()
            .take(5)
            .map(|r| {
                let changes = r.adjustments.as_ref().map(|list| {
                    Node::Array(list.iter().map(|x| Obj::new().put("setting", x.setting.as_str()).put("direction", x.direction.as_str()).put("label", x.label.as_str()).done()).collect())
                });
                Obj::new()
                    .put("severity", r.severity.as_str())
                    .put("text", r.text.as_str())
                    .opt("detail", (!r.detail.is_empty()).then(|| r.detail.as_str()))
                    .opt("changes", changes)
                    .done()
            })
            .collect();
        Ok(Obj::new()
            .put("session_id", sid)
            .put("car", a.car.as_str())
            .put("track", a.track.as_str())
            .put("wet", advice.is_wet)
            .put(
                "current",
                Obj::new()
                    .opt("front_wing_setting", positive(a.setup_wing_front, 0))
                    .opt("rear_wing_setting", positive(a.setup_wing_rear, 0))
                    .opt("abs_level", (a.setup_anti_lock > 0).then_some(a.setup_anti_lock))
                    .opt("traction_control_level", (a.setup_traction_control > 0).then_some(a.setup_traction_control)),
            )
            .put("advice", Node::Array(recommendations))
            .opt("summary", (!advice.narrative.is_empty()).then(|| advice.narrative.as_str()))
            .done())
    }

    // ── Race and coaches ────────────────────────────────────────────────────────────────────

    fn race_state(&self, sid: i32, names: bool) -> Fail<Node> {
        if let Some(live) = self.live.as_ref().filter(|_| self.is_live(sid)) {
            let field = live.field();
            if let (true, Some(me)) = (field.len() >= 2, field.iter().find(|d| d.is_player)) {
                let mut seen: Vec<&str> = Vec::new();
                for class in field.iter().map(|d| d.class.as_str()).filter(|c| !c.is_empty()) {
                    if !seen.contains(&class) {
                        seen.push(class);
                    }
                }
                let classes = seen.len() > 1;
                let car = |d: &super::host::FieldCar, gap: Option<f32>| {
                    Obj::new()
                        .put("position", d.position)
                        .opt("class_position", (classes && d.class_position > 0).then_some(d.class_position))
                        .opt("car_class", (classes && !d.class.is_empty()).then(|| d.class.as_str()))
                        .opt("name", names.then(|| d.name.as_str()))
                        .opt("gap_s", gap.and_then(|g| round(g, 1)))
                        .opt("best_lap_s", positive(d.best_lap, 3))
                        .put("laps", d.laps_completed)
                        .opt("in_pit", d.in_pit.then_some(true))
                        .put("pit_stops", d.pit_stops)
                        .done()
                };
                let mut ahead: Vec<&super::host::FieldCar> = field.iter().filter(|d| d.position < me.position).collect();
                ahead.sort_by(|a, b| b.position.cmp(&a.position));
                let mut behind: Vec<&super::host::FieldCar> = field.iter().filter(|d| d.position > me.position).collect();
                behind.sort_by(|a, b| a.position.cmp(&b.position));
                return Ok(Obj::new()
                    .put("live", true)
                    .put("position", me.position)
                    .opt("class_position", (classes && me.class_position > 0).then_some(me.class_position))
                    .opt("car_class", (classes && !me.class.is_empty()).then(|| me.class.as_str()))
                    .put("cars", field.len() as i64)
                    .opt("grid", (me.grid > 0).then_some(me.grid))
                    .put("laps", me.laps_completed)
                    .opt("best_lap_s", positive(me.best_lap, 3))
                    .put("pit_stops", me.pit_stops)
                    .put("ahead", Node::Array(ahead.iter().take(3).map(|d| car(d, live.gap_between(&d.name, &me.name))).collect()))
                    .put("behind", Node::Array(behind.iter().take(3).map(|d| car(d, live.gap_between(&me.name, &d.name))).collect()))
                    .done());
            }
        }

        // After the race: the coaches' note of the session (SaveCoachNote at its end)
        let info = self.track(sid)?;
        let memories = self.store.get_session_memories(&info.game, &info.track, &info.variation, sid.wrapping_add(1), 1);
        if let Some((note, finish)) = memories.iter().find(|m| m.session_id == sid).and_then(|note| note.finish_rank.map(|f| (note, f))) {
            return Ok(Obj::new()
                .put("live", false)
                .put("finish_position", finish)
                .opt("grid_position", note.grid_rank)
                .opt("cars", note.field_size)
                .opt("car_class", note.class_name.as_deref())
                .done());
        }
        Ok(Obj::new().put("live", false).put("note", "no race data for this session").done())
    }

    fn coach_log(&self, args: &Node, sid: i32) -> Fail<Node> {
        let Some(live) = self.live.as_ref().filter(|_| self.is_live(sid)) else {
            return Ok(Obj::new().put("live", false).put("lines", Node::Array(Vec::new())).put("note", "the coach log is only kept while driving").done());
        };
        let count = int_arg(args, "count").unwrap_or(MAX_LINES).clamp(1, 40) as usize;
        let now = self.now();
        let lines = live.recent_lines();
        Ok(Obj::new()
            .put("live", true)
            .put(
                "lines",
                Node::Array(
                    lines[lines.len().saturating_sub(count)..]
                        .iter()
                        .map(|l| Obj::new().put("seconds_ago", ((now - l.at).round_ties_even() as i32).max(0)).put("coach", l.coach.as_str()).put("text", l.text.as_str()).done())
                        .collect(),
                ),
            )
            .done())
    }

    fn session_car(&self, session_id: i32) -> Fail<Option<String>> {
        let conn = self.open()?;
        Ok(match store_error(scalar(&conn, "SELECT car FROM sessions WHERE id = $id", &p! { "$id" => session_id }))? {
            Some(Value::Text(car)) => Some(car),
            _ => None,
        })
    }

    fn coach_memory(&self, sid: i32) -> Fail<Node> {
        let info = self.track(sid)?;
        let memories = self.store.get_session_memories(&info.game, &info.track, &info.variation, sid, 5);
        let others = self.store.get_other_game_memories(&info.game, &info.track, &info.variation, info.length, sid, 5);
        let now = self.now();
        let car = self.session_car(sid)?.filter(|c| !c.is_empty());
        let focus = car.as_deref().and_then(|car| self.store.get_coach_focus_turn(&info.game, &info.track, &info.variation, car, sid));
        // The plan of an earlier debrief here with this car: did the driver gain where it said?
        let plan = car.as_deref().and_then(|car| self.store.get_coach_focus_plan(&info.game, &info.track, &info.variation, car, sid));
        // A start that is not known is the C#'s DateTime.MinValue: the first day of the year 1
        let date = |started: Option<f64>| started.map_or_else(|| "0001-01-01".to_string(), local_ymd);
        let days_ago = |started: Option<f64>| {
            let local_start = started.map_or(-62_135_596_800.0, local_seconds);
            (((local_seconds(now) - local_start) / 86_400.0) as i32).max(0)
        };
        Ok(Obj::new()
            .put("track", info.track.as_str())
            .put(
                "earlier_sessions",
                Node::Array(
                    memories
                        .iter()
                        .map(|m| {
                            Obj::new()
                                .put("date", date(m.started_utc))
                                .put("days_ago", days_ago(m.started_utc))
                                .put("car", m.car.as_str())
                                .put("session_type", m.session_type.as_str())
                                .opt("wet", m.wet.then_some(true))
                                .put("laps", m.laps)
                                .opt("best_lap", lap_time(m.best_lap))
                                .opt("best_lap_s", positive(m.best_lap, 3))
                                .put("spins", m.spins)
                                .put("offs", m.off_distances.len() as i64)
                                .opt("finish_position", m.finish_rank)
                                .opt("grid_position", m.grid_rank)
                                .opt("cars", m.field_size)
                                .opt("car_class", m.class_name.as_deref())
                                .opt("carlo_last_setup_step", setup_step(m.setup_step.as_deref()))
                                .done()
                        })
                        .collect(),
                ),
            )
            // The same circuit in other games: known corners and lines, but other cars and physics, so no lap time to beat
            .put(
                "same_circuit_other_games",
                Node::Array(
                    others
                        .iter()
                        .map(|m| {
                            Obj::new()
                                .put("game", m.game.as_str())
                                .put("date", date(m.started_utc))
                                .put("car", m.car.as_str())
                                .put("session_type", m.session_type.as_str())
                                .put("laps", m.laps)
                                .opt("best_lap", lap_time(m.best_lap))
                                .done()
                        })
                        .collect(),
                ),
            )
            .opt("jack_focus_corner_last_time", focus)
            .opt(
                "last_debrief_plan",
                plan.map(|p| {
                    Obj::new()
                        .put("after_session", p.session_id)
                        .put("date", local_ymd(p.saved_utc.unix_seconds()))
                        .put(
                            "points",
                            Node::Array(p.points.iter().map(|x| Obj::new().put("corner", x.corner).put("aspect", x.aspect.as_str()).opt("why", x.why.as_deref()).done()).collect()),
                        )
                        .done()
                }),
            )
            .done())
    }

    /// One point of the plan for the next session (see [`FocusPoint`]). Checked here, saved by the caller: the corner
    /// must be on this track's corner map, and the session must be over (a plan made while driving would be replaced
    /// by Jack's own focus at once).
    fn plan_next_session(&self, args: &Node, sid: i32) -> Fail<Node> {
        if self.is_live(sid) {
            return Err("plan the next session after this one has ended".to_string());
        }
        let corner = int_arg(args, "corner").ok_or("'corner' is required")?;
        let aspect = str_arg(args, "aspect").unwrap_or_default().trim().to_lowercase();
        if !FocusPoint::ASPECTS.iter().any(|a| a.0 == aspect) {
            return Err(format!("'aspect' must be one of {}", FocusPoint::ASPECTS.iter().map(|a| a.0).collect::<Vec<_>>().join(", ")));
        }
        let info = self.track(sid)?;
        let map = self.map(&info).ok_or("no corner map for this track yet: no corner to plan")?;
        if map.turn_by_number(corner).is_none() {
            return Err(format!("no corner {corner} on this map; corners are {}", map.turns.iter().map(|x| x.number.to_string()).collect::<Vec<_>>().join(", ")));
        }
        let why = str_arg(args, "why").map(|w| prefix(w.trim(), 200).to_string()).filter(|w| !w.is_empty());
        Ok(Obj::new()
            .put("planned", Obj::new().put("session_id", sid).put("corner", corner).put("aspect", aspect).opt("why", why))
            .put("note", "saved when the debrief is done; Jack opens the next session here with the first point")
            .done())
    }

    fn driver_profile(&self) -> Fail<Node> {
        let conn = self.open()?;
        const WITH_LAPS: &str = "EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)";
        let counts = store_error(query_first(
            &conn,
            &format!("SELECT COUNT(*), COUNT(DISTINCT s.track), COUNT(DISTINCT s.car) FROM sessions s WHERE {WITH_LAPS}"),
            &p! {},
            |r| Ok((r.m_int32(0)?, r.m_int32(1)?, r.m_int32(2)?)),
        ))?
        .unwrap_or((0, 0, 0));

        let mut top = Vec::new();
        store_error(query(
            &conn,
            &format!("SELECT s.track, COUNT(*) AS n FROM sessions s WHERE {WITH_LAPS} GROUP BY s.track ORDER BY n DESC LIMIT 5"),
            &p! {},
            |r| {
                top.push(Obj::new().put("track", r.m_string(0)?).put("sessions", r.m_int32(1)?).done());
                Ok(())
            },
        ))?;

        let mut recent = Vec::new();
        store_error(query(
            &conn,
            &format!(
                "SELECT s.id, s.track, s.car, s.session_type, s.started_at,
                    (SELECT MIN(l.lap_time) FROM lap_times l WHERE l.session_id = s.id AND l.valid = 1 AND l.lap_time > 0)
                FROM sessions s WHERE {WITH_LAPS} ORDER BY s.id DESC LIMIT 5"
            ),
            &p! {},
            |r| {
                let best = if r.m_is_null(5)? { 0.0 } else { r.m_double(5)? as f32 };
                let started = r.m_string(4)?;
                recent.push(
                    Obj::new()
                        .put("session_id", r.m_int32(0)?)
                        .put("track", r.m_string(1)?)
                        .put("car", r.m_string(2)?)
                        .put("session_type", r.m_string(3)?)
                        .put("date", prefix(&started, 10))
                        .opt("best_lap", lap_time(best))
                        .opt("best_lap_s", positive(best, 3))
                        .done(),
                );
                Ok(())
            },
        ))?;

        Ok(Obj::new()
            .put("sessions", counts.0)
            .put("tracks", counts.1)
            .put("cars", counts.2)
            .put("most_driven_tracks", Node::Array(top))
            .put("latest_sessions", Node::Array(recent))
            .done())
    }
}

fn tool(name: &str, description: &str, parameters: Node, inner: &Arc<Inner>, run: impl Fn(&Inner, &Node) -> Fail<Node> + Send + Sync + 'static) -> AiTool {
    let inner = inner.clone();
    AiTool::new(name, description, parameters, move |args| -> ToolResult { run(&inner, args).map(|node| ToolJson::serialize(&node)) })
}

fn build(inner: &Arc<Inner>, names: bool, session: i32) -> Vec<AiTool> {
    let aspects: Vec<&str> = FocusPoint::ASPECTS.iter().map(|a| a.0).collect();
    vec![
        tool(
            "session_overview",
            "The session the driver is in or just drove: game, track, car, session type, laps, best and average lap, \
             consistency, lap time trend, weather, offs and crashes.",
            ToolSchema::none(),
            inner,
            move |i, _| i.session_overview(i.session(session)?),
        ),
        tool(
            "lap_list",
            "Every lap of the session with its time, sector times, whether it was valid and the gap to the best lap; \
             also the best sectors and the theoretical best lap.",
            ToolSchema::none(),
            inner,
            move |i, _| i.lap_list(i.session(session)?),
        ),
        tool(
            "lap_compare",
            "Where one lap won or lost time against another: per sector and per corner (positive delta = the lap was slower \
             there). Use it to explain why a lap was slow or fast.",
            ToolSchema::object(vec![
                ("lap", ToolSchema::integer("The lap number to look at (from lap_list)."), true),
                ("against", ToolSchema::text("What to compare with: 'best' (the best valid lap), 'previous', or a lap number.", &[]), false),
                ("run", ToolSchema::integer("Only when lap_list shows runs: which run the laps are in. Default: the last."), false),
            ]),
            inner,
            move |i, a| i.lap_compare(a, i.session(session)?),
        ),
        tool(
            "corner_stats",
            "How the driver takes the corners, measured the way Jack measures them, with the circuit's corner numbers. \
             Without a corner: every corner with the time lost against the driver's own best pass, worst first, and \
             best_corners_together: his fastest corners of the session joined into one lap, next to his best lap. \
             With a corner: the best and the typical pass (braking point, speeds, gear, throttle) and what differs.",
            ToolSchema::object(vec![("corner", ToolSchema::integer("The corner number, as in the summary. Leave out for all corners."), false)]),
            inner,
            move |i, a| i.corner_stats(a, i.session(session)?),
        ),
        tool(
            "track_guide",
            "PitCrew's own notes for this track: character, learning order, and per corner the braking reference, apex, exit \
             and the usual mistake. Pass them on in your own words.",
            ToolSchema::object(vec![("corner", ToolSchema::integer("One corner's note only. Leave out for the whole guide."), false)]),
            inner,
            move |i, a| i.track_guide(a, i.session(session)?),
        ),
        tool(
            "fuel_plan",
            "Fuel: while driving, Carlo's live plan (fuel now, litres per lap, laps of fuel, laps to go, planned stops and \
             what to add); after a session, what the session used.",
            ToolSchema::none(),
            inner,
            move |i, _| i.fuel_plan(i.session(session)?),
        ),
        tool(
            "tyres_brakes",
            "Tyre temperatures and wear per lap, inner/centre/outer temperatures with pressure and what they suggest, brake \
             temperatures and bottoming. Wheel order is always FL, FR, RL, RR.",
            ToolSchema::none(),
            inner,
            move |i, _| i.tyres_brakes(i.session(session)?),
        ),
        tool(
            "setup_advice",
            "The car's current setup values and PitCrew's setup advice for this session, most important first.",
            ToolSchema::none(),
            inner,
            move |i, _| i.setup_advice(i.session(session)?),
        ),
        tool(
            "race_state",
            "The race now: position (in the class in a multiclass race), the cars just ahead and behind with gaps, laps and \
             pit stops. After a race: where the driver started and finished.",
            ToolSchema::none(),
            inner,
            move |i, _| i.race_state(i.session(session)?, names),
        ),
        tool(
            "coach_log",
            "What the PitCrew coaches already said this session, newest last, so you don't repeat them.",
            ToolSchema::object(vec![("count", ToolSchema::integer("How many lines, newest first. Default 15."), false)]),
            inner,
            move |i, a| i.coach_log(a, i.session(session)?),
        ),
        tool(
            "coach_memory",
            "The driver's earlier sessions on this track: date, car, best lap, spins and offs, race results, Carlo's last \
             setup step and the corner Jack worked on last time; and the sessions on the same circuit in other games (the \
             corners and lines carry over, the lap times do not: another car, other physics).",
            ToolSchema::none(),
            inner,
            move |i, _| i.coach_memory(i.session(session)?),
        ),
        tool(
            "driver_profile",
            "The driver over all sessions: how many, which tracks most, and the latest sessions with their best laps.",
            ToolSchema::none(),
            inner,
            |i, _| i.driver_profile(),
        ),
        tool(
            "plan_next_session",
            "At the end of a debrief: plan the driver's next session on this track. Call it once per point, at most three, the \
             most important first: a corner (from corner_stats) and what to work on there. Jack starts the next session on \
             this track with the first point, when the data still points there.",
            ToolSchema::object(vec![
                ("corner", ToolSchema::integer("The corner number, as corner_stats gives it."), true),
                (
                    "aspect",
                    ToolSchema::text(
                        "What to work on, lowest rung first: consistency (the same brake marker and pressure \
                         every lap), minimum_speed (speed through the middle), line (turn-in, using the width, back on the throttle), \
                         trail_braking, brake_point (only once the rest holds).",
                        &aspects,
                    ),
                    true,
                ),
                ("why", ToolSchema::text("One short sentence in the driver's language: why this corner and this point.", &[]), false),
            ]),
            inner,
            move |i, a| i.plan_next_session(a, i.session(session)?),
        ),
    ]
}

impl CoachTools {
    /// Added to Jack's debrief question when he has plan_next_session. English, like the other rules.
    pub const PLAN_INSTRUCTION: &'static str = "At the end, plan the next session on this track with plan_next_session: one to three points, the most important first, \
and say them in your answer too.";

    /// `live`: the running session, when there is one. `clock`: seconds since 1970; `None` for the system's.
    pub fn new(
        store: Arc<LocalTelemetryStore>, live: Option<Arc<dyn CoachLive>>, analyzer: Arc<dyn SessionAnalyzer>, advisor: Arc<dyn SetupAdvisor>,
        host: Arc<dyn AiHost>, clock: Option<Clock>,
    ) -> Self {
        let clock = clock.unwrap_or_else(|| Arc::new(|| std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0.0, |d| d.as_secs_f64())));
        let inner = Arc::new(Inner {
            store,
            live,
            analyzer,
            advisor,
            host,
            clock,
            session_id: AtomicI32::new(0),
            analyses: Mutex::new(HashMap::new()),
            corners: Mutex::new(HashMap::new()),
        });
        let all = build(&inner, false, 0);
        let with_names = build(&inner, true, 0);
        CoachTools { inner, all, with_names }
    }

    /// The session the tools talk about: 0 = the live one while driving, otherwise the latest with timed laps.
    pub fn session_id(&self) -> i32 {
        self.inner.session_id.load(Ordering::SeqCst)
    }

    pub fn set_session_id(&self, session_id: i32) {
        self.inner.session_id.store(session_id, Ordering::SeqCst);
    }

    /// Every tool, for an unknown persona and the MCP server (race_state without other drivers' names).
    pub fn all(&self) -> &[AiTool] {
        &self.all
    }

    /// A coach's tools. `session_id`: the session these tools talk about; 0: [`Self::session_id`], the live one, or
    /// the latest. A report on one session passes its id, so two reports at once never share a setting.
    pub fn tools_for(&self, persona: &str, session_id: i32) -> ToolSet {
        let with_names = persona.eq_ignore_ascii_case("Fred");
        let built;
        let source: &[AiTool] = if session_id > 0 {
            built = build(&self.inner, with_names, session_id);
            &built
        } else if with_names {
            &self.with_names
        } else {
            &self.all
        };
        let tools: Vec<AiTool> = match PERSONA_TOOLS.iter().find(|(name, _)| name.eq_ignore_ascii_case(persona)) {
            Some((_, names)) => names.iter().filter_map(|n| source.iter().find(|t| t.name == *n).cloned()).collect(),
            None => source.iter().filter(|t| t.name != "track_guide").cloned().collect(),
        };
        // The command-line providers get the same tools from PitCrew's MCP server: it needs the session as a number.
        // The MCP server reads the database only, so the live tools (race now, Carlo's live plan, the coach log) are
        // the API providers' alone.
        let inner = self.inner.clone();
        let persona = persona.to_string();
        ToolSet {
            tools,
            launch: Some(Arc::new(move || {
                Ok(McpLaunch { db_path: inner.store.get_database_path(), session_id: inner.session(session_id)?, persona: persona.clone(), lang: inner.host.language() })
            })),
        }
    }

    /// The latest session with timed laps on a track (as the sessions table names it), or 0.
    pub fn latest_session_on(&self, track: &str) -> Fail<i32> {
        let conn = self.inner.open()?;
        let latest = store_error(scalar(
            &conn,
            "SELECT MAX(s.id) FROM sessions s WHERE s.track = $t
                            AND EXISTS (SELECT 1 FROM lap_times l WHERE l.session_id = s.id AND l.lap_time > 0)",
            &p! { "$t" => track },
        ))?;
        Ok(match latest {
            Some(Value::Integer(id)) => id as i32,
            _ => 0,
        })
    }

    /// Runs one tool and returns its JSON, for the test tool and the MCP server. Errors come back as
    /// `{"error": ...}`; `Err` for a tool there is none of (the C#'s ArgumentException).
    pub fn run(&self, name: &str, arguments_json: &str, with_names: bool) -> Fail<String> {
        let tools = if with_names { &self.with_names } else { &self.all };
        let tool = tools.iter().find(|t| t.name == name).ok_or_else(|| format!("no tool '{name}'"))?;
        let outcome = Node::parse(if arguments_json.trim().is_empty() { "{}" } else { arguments_json }).map_err(|e| e.0).and_then(|args| (tool.run)(&args));
        Ok(outcome.unwrap_or_else(|message| ToolJson::error(&message)))
    }

    /// The plan a conversation made: its plan_next_session calls that went through, in order, one point per corner,
    /// at most three. The caller saves it (LocalTelemetryStore.SaveCoachFocusPlan): the tools only read.
    pub fn planned_focus(calls: &[AiToolCall]) -> Vec<FocusPoint> {
        let mut points: Vec<FocusPoint> = Vec::new();
        for call in calls.iter().filter(|c| c.name == "plan_next_session" && !c.failed) {
            let Ok(root) = Node::parse(&call.result) else { continue };
            let Some(planned) = root.get("planned") else { continue };
            let (Some(session_id), Some(corner)) = (planned.get("session_id").and_then(Node::as_i32), planned.get("corner").and_then(Node::as_i32)) else {
                continue;
            };
            let aspect = planned.get("aspect").and_then(Node::as_str).unwrap_or("");
            let point = FocusPoint::new(session_id, corner, aspect, planned.get("why").and_then(Node::as_str));
            if !point.is_known_aspect() || points.iter().any(|x| x.corner == point.corner) {
                continue;
            }
            points.push(point);
            if points.len() == 3 {
                break;
            }
        }
        points
    }
}

/// One recorded lap as distance against time, for the time between two points of the lap. Built from the telemetry
/// rows of that lap (lap_distance, lap_time), with the line at 0 s and the lap's own time at the far end, so the
/// stretches add up to the lap time exactly.
struct LapClock {
    distance: Vec<f32>,
    time: Vec<f32>,
}

impl LapClock {
    /// The lap, or `None` when its recording doesn't cover it (an out lap, a garage visit, or no longer kept).
    fn read(inner: &Inner, session_id: i32, telemetry_lap: i32, lap_time: f32, length: f32) -> Fail<Option<LapClock>> {
        if length <= 0.0 || lap_time <= 0.0 {
            return Ok(None);
        }
        let mut distance: Vec<f32> = vec![0.0];
        let mut time: Vec<f32> = vec![0.0];
        let conn = inner.open()?;
        let mut started = false;
        store_error(query(
            &conn,
            "SELECT lap_distance, lap_time FROM telemetry
                                WHERE session_id = $s AND lap = $l AND lap_time > 0 AND lap_distance >= 0 ORDER BY id",
            &p! { "$s" => session_id, "$l" => telemetry_lap },
            |r| {
                let (d, t) = (r.m_double(0)? as f32, r.m_double(1)? as f32);
                // Rows before the line (the end of the lap before, the pit exit) are skipped; after it, only forward
                if !started {
                    if d > 200.0 {
                        return Ok(());
                    }
                    started = true;
                }
                if d <= distance[distance.len() - 1] || t < time[time.len() - 1] || d >= length || t >= lap_time {
                    return Ok(());
                }
                distance.push(d);
                time.push(t);
                Ok(())
            },
        ))?;
        // Covered from near the line to near the end, without a hole longer than a few hundred metres
        if distance.len() < 20 || distance[1] > 60.0 || distance[distance.len() - 1] < length - 60.0 {
            return Ok(None);
        }
        if distance.windows(2).any(|w| w[1] - w[0] > 300.0) {
            return Ok(None);
        }
        distance.push(length);
        time.push(lap_time);
        Ok(Some(LapClock { distance, time }))
    }

    fn at(&self, d: f32) -> f32 {
        let last = self.distance.len() - 1;
        if d <= 0.0 {
            return 0.0;
        }
        if d >= self.distance[last] {
            return self.time[last];
        }
        match self.distance.binary_search_by(|probe| probe.partial_cmp(&d).unwrap_or(std::cmp::Ordering::Less)) {
            Ok(i) => self.time[i],
            Err(i) => {
                let f = (d - self.distance[i - 1]) / (self.distance[i] - self.distance[i - 1]);
                self.time[i - 1] + f * (self.time[i] - self.time[i - 1])
            }
        }
    }

    fn between(&self, from: f32, to: f32) -> f32 {
        self.at(to) - self.at(from)
    }
}
