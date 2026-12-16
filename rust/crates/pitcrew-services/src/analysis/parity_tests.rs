//! The port held to what the C# gave. `testdata/GoldenGenerator.cs` wrote a database of made-up sessions through the
//! C# `LocalTelemetryStore`, ran every C# analysis class on it and wrote down what came out (`testdata/golden.txt`);
//! the tests here run the port on the same database and the same files and compare line for line.
//!
//! The dumps below follow `GoldenGenerator.cs` (`G.Dump`: every public property of an object, by its name in lower
//! case without underscores, in the order of those names): change both together.

use super::car_setup_picture::{CarSetupMark, CarSetupPicture, CarSetupWheel};
use super::coach_report_formatter::{format_time, CoachReport, CoachReportFormatter};
use super::corner_analysis_engine::{CornerAnalysis, CornerAnalysisEngine};
use super::corner_detection_service::CornerDetectionService;
use super::local_benchmark_engine::{
    calculate_percentile, CommunityBenchmark, CommunitySetupBenchmark, LocalBenchmarkEngine, PersonalBenchmark,
    PersonalCornerBenchmark,
};
use super::local_rating_calculator::{LocalDriverRatings, LocalRatingCalculator, LocalRatingHistoryEntry};
use super::local_setup_advisor::{
    LocalSetupAdvisor, SetupAdjustment, SetupAdviceResult, SetupCategory, SetupRecommendation, SetupValue,
};
use super::night_proposals::{NightPoint, NightProposal, NightProposalSet, NightProposalStore};
use super::post_session_analyzer::*;
use super::reference_lap::RivalLap;
use super::session_corners::SessionCorners;
use super::stand_ins::testing::TableTexts;
use super::text::{custom_f32, custom_f64, dotnet_sort, fixed, float_text, signed_one_decimal, string_format, TextArg};
use crate::api::ReferenceLapStore;
use crate::storage::corner_models::{Corner, CornerPassData, TrackLayout};
use crate::storage::dotnet::new_guid_n;
use crate::storage::LocalTelemetryStore;
use pitcrew_core::coaching::{CoachSample, FindingKind};
use pitcrew_core::models::{GameState, SessionState, TelemetryData};
use std::collections::HashMap;
use std::io::Read;
use std::path::{Path, PathBuf};
use std::sync::Once;

const AMS2: &str = "Automobilista 2";
const TRACK: &str = "Testring";
const LAYOUT: &str = "GP";
const CAR: &str = "Formula Test";

// ── The test's own folders and the golden file ──────────────────────────────

fn testdata(name: &str) -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("src").join("analysis").join("testdata").join(name)
}

/// The lines of one section ("== name") of what the C# gave. Where the C# ended a line of a report (`AppendLine`,
/// "\r\n" on the Windows PC that wrote the file), this system's line end is expected.
fn section(name: &str) -> Vec<String> {
    let text = std::fs::read_to_string(testdata("golden.txt")).expect("the golden file of the C# analysis");
    let mut lines = Vec::new();
    let mut inside = false;
    for line in text.trim_start_matches('\u{feff}').lines() {
        if let Some(title) = line.strip_prefix("== ") {
            inside = title == name;
        } else if inside {
            lines.push(if cfg!(windows) { line.to_string() } else { line.replace("\\r\\n", "\\n") });
        }
    }
    assert!(!lines.is_empty(), "no section '{name}' in the golden file");
    lines
}

/// A folder of this test's own under the temp folder, removed when the test is done. The logs of the test go there
/// too, not to the player's log folder.
struct TempFolder(PathBuf);

impl TempFolder {
    fn new(what: &str) -> TempFolder {
        static LOGS: Once = Once::new();
        LOGS.call_once(|| {
            let logs = std::env::temp_dir().join(format!("pitcrew-rust-test-logs-{}", new_guid_n()));
            std::env::set_var(crate::logging::app_log::FOLDER_VARIABLE, logs);
        });
        let path = std::env::temp_dir().join(format!("pitcrew-rust-{what}-{}", new_guid_n()));
        std::fs::create_dir_all(&path).unwrap();
        TempFolder(path)
    }

    fn text(&self) -> String {
        self.0.to_string_lossy().into_owned()
    }
}

impl Drop for TempFolder {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

/// The database the C# store wrote, unpacked into a folder of this test and opened by the port's store.
fn csharp_database(what: &str) -> (TempFolder, LocalTelemetryStore) {
    let folder = TempFolder::new(what);
    let packed = std::fs::read(testdata("analysis.db.gz")).expect("the database the C# store wrote");
    let mut database = Vec::new();
    flate2::read::GzDecoder::new(packed.as_slice()).read_to_end(&mut database).unwrap();
    std::fs::write(folder.0.join("telemetry.db"), database).unwrap();
    let store = LocalTelemetryStore::new();
    assert!(store.initialize(Some(&folder.text())), "{:?}", store.last_init_error());
    (folder, store)
}

fn english() -> TableTexts {
    let text = std::fs::read_to_string(testdata("strings.json")).expect("the English texts");
    TableTexts(serde_json::from_str::<HashMap<String, String>>(text.trim_start_matches('\u{feff}')).unwrap())
}

/// The first lines that differ, with their place.
fn assert_same_lines(what: &str, expected: &[String], actual: &[String]) {
    let mut differences = Vec::new();
    for i in 0..expected.len().max(actual.len()) {
        let (e, a) = (expected.get(i), actual.get(i));
        if e != a {
            let cut = |line: Option<&String>| {
                line.map_or("<no line>".to_string(), |l| {
                    let same = e.zip(a).map_or(0, |(e, a)| e.chars().zip(a.chars()).take_while(|(x, y)| x == y).count());
                    l.chars().skip(same.saturating_sub(70)).take(240).collect::<String>()
                })
            };
            differences.push(format!("line {}:\n  C#:   {}\n  Rust: {}", i + 1, cut(e), cut(a)));
            if differences.len() >= 400 {
                break;
            }
        }
    }
    if differences.is_empty() {
        return;
    }
    // The whole list next to the test (the panic shows the first few): PITCREW_PARITY_DIFF names the folder
    if let Some(folder) = std::env::var_os("PITCREW_PARITY_DIFF") {
        let _ = std::fs::write(Path::new(&folder).join(format!("analysis-{}.txt", what.replace(' ', "-"))), differences.join("\n"));
    }
    let total = differences.len();
    differences.truncate(12);
    panic!(
        "{what}: the port differs from the C# on {total} lines ({} against {})\n{}",
        expected.len(),
        actual.len(),
        differences.join("\n")
    );
}

// ── A value as the generator writes it ──────────────────────────────────────

fn text(s: &str) -> String {
    format!("t:\"{}\"", s.replace('\\', "\\\\").replace('"', "\\\"").replace('\r', "\\r").replace('\n', "\\n"))
}

fn f(v: f32) -> String {
    if v.is_nan() {
        "f:nan".to_string()
    } else {
        format!("f:{:08x}", v.to_bits())
    }
}

fn opt(v: Option<f32>) -> String {
    v.map_or("n".to_string(), f)
}

/// The value a word of the golden file stands for ("f:42c80000", "i:3", "n").
fn float_of(word: &str) -> f32 {
    match word {
        "f:nan" => f32::NAN,
        _ => f32::from_bits(u32::from_str_radix(word.strip_prefix("f:").expect("a float"), 16).unwrap()),
    }
}

fn unescape(word: &str) -> String {
    let inner = word.strip_prefix("t:\"").and_then(|w| w.strip_suffix('"')).expect("a text");
    let mut out = String::new();
    let mut chars = inner.chars();
    while let Some(c) = chars.next() {
        if c != '\\' {
            out.push(c);
            continue;
        }
        match chars.next() {
            Some('r') => out.push('\r'),
            Some('n') => out.push('\n'),
            Some(other) => out.push(other),
            None => {}
        }
    }
    out
}

/// `G.Dump`: one value, or one object with everything in it, as lines "path = value".
trait Dump {
    fn dump(&self, w: &mut Vec<String>, path: &str);
}

macro_rules! plain {
    ($type:ty, $self:ident => $value:expr) => {
        impl Dump for $type {
            fn dump(&$self, w: &mut Vec<String>, path: &str) {
                w.push(format!("{path} = {}", $value));
            }
        }
    };
}
plain!(bool, self => format!("b:{}", i32::from(*self)));
plain!(i32, self => format!("i:{self}"));
plain!(i64, self => format!("i:{self}"));
plain!(f32, self => f(*self));
plain!(String, self => text(self));
plain!(FindingKind, self => format!("i:{}", *self as i64));
plain!(SetupValue, self => match self {
    SetupValue::Float(v) => f(*v),
    SetupValue::Int(n) => format!("i:{n}"),
});

impl<T: Dump> Dump for Option<T> {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        match self {
            Some(value) => value.dump(w, path),
            None => w.push(format!("{path} = n")),
        }
    }
}

impl<T: Dump> Dump for [T] {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        w.push(format!("{path}.len = i:{}", self.len()));
        for (i, item) in self.iter().enumerate() {
            item.dump(w, &format!("{path}[{i}]"));
        }
    }
}

impl<T: Dump> Dump for Vec<T> {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        self.as_slice().dump(w, path);
    }
}

impl<T: Dump, const N: usize> Dump for [T; N] {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        self.as_slice().dump(w, path);
    }
}

/// A C# tuple: its items by number.
impl Dump for (String, i32) {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        self.0.dump(w, &format!("{path}.0"));
        self.1.dump(w, &format!("{path}.1"));
    }
}

/// An entry of a C# dictionary: its key and its value.
macro_rules! entry {
    ($value:ty) => {
        impl Dump for (String, $value) {
            fn dump(&self, w: &mut Vec<String>, path: &str) {
                self.0.dump(w, &format!("{path}.key"));
                self.1.dump(w, &format!("{path}.value"));
            }
        }
    };
}
entry!(SetupValue);
entry!(CarSetupMark);

/// The members of an object in the order of their names: the fields named (a Rust field is the C# property with
/// underscores between its words), and what the C# computes as `"name" => value`.
macro_rules! members {
    ($w:expr, $path:expr, $obj:expr; [$($field:ident),* $(,)?] $(, $name:literal => $value:expr)* $(,)?) => {{
        let mut members: Vec<(String, Vec<String>)> = Vec::new();
        $({
            let name = stringify!($field).replace('_', "");
            let mut lines = Vec::new();
            $obj.$field.dump(&mut lines, &format!("{}.{}", $path, name));
            members.push((name, lines));
        })*
        $({
            let mut lines = Vec::new();
            $value.dump(&mut lines, &format!("{}.{}", $path, $name));
            members.push(($name.to_string(), lines));
        })*
        members.sort_by(|a, b| a.0.cmp(&b.0));
        for (_, lines) in members {
            $w.extend(lines);
        }
    }};
}

macro_rules! object {
    ($type:ty; [$($field:ident),* $(,)?]) => {
        impl Dump for $type {
            fn dump(&self, w: &mut Vec<String>, path: &str) {
                members!(w, path, self; [$($field),*]);
            }
        }
    };
}

impl Dump for SessionAnalysis {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        members!(w, path, self; [
            session_id, has_data, track, car, session_type, game_name, started_at, ended_at, setup_brake_bias,
            setup_wing_front, setup_wing_rear, fuel_capacity, ambient_temp, track_temp, rain_density, track_length,
            total_frames, lap_times, valid_laps, best_lap_time, worst_lap_time, avg_lap_time, lap_time_mad,
            consistency_laps, lap_time_std, consistency_rating, lap_time_trend, lap_time_trend_seconds, lap_times_detail,
            braking_analysis, throttle_analysis, steering_analysis, g_force_analysis, tyre_degradation,
            ride_height_analysis, tyre_surface_analysis, driving_metrics, sector_analysis, corner_analysis,
            safety_metrics, brake_temperatures, fuel_analysis, duration_minutes, setup_tyre_pressure_fl,
            setup_tyre_pressure_fr, setup_tyre_pressure_rl, setup_tyre_pressure_rr, setup_anti_lock,
            setup_traction_control, setup_ride_height_fl, setup_ride_height_fr, setup_ride_height_rl, setup_ride_height_rr,
        ], "trendimproving" => self.trend_improving(), "trenddeteriorating" => self.trend_deteriorating());
    }
}
object!(LapTimeEntry; [lap_number, lap_time, sector1, sector2, sector3, valid]);
object!(LapDetail; [lap, time, delta_to_best, sector1, sector2, sector3]);
object!(BrakingAnalysisResult; [avg_brake_pressure, max_brake_pressure, trail_braking_ratio, heavy_braking_pct, medium_braking_pct, light_braking_pct, brake_throttle_overlap_pct]);
object!(ThrottleAnalysisResult; [full_throttle_pct, partial_throttle_pct, light_throttle_pct, coasting_pct, avg_throttle_when_accelerating]);
object!(SteeringAnalysisResult; [max_steering_angle, avg_steering_angle, turning_right_pct, turning_left_pct, straight_pct]);
object!(GForceAnalysisResult; [max_lateral_g, avg_lateral_g, max_braking_g, max_acceleration_g]);
object!(TyreDegradationResult; [per_lap_data, temp_trend, total_wear_fl, total_wear_fr, total_wear_rl, total_wear_rr]);
object!(TyreLapData; [lap, avg_temp_fl, avg_temp_fr, avg_temp_rl, avg_temp_rr, wear_fl, wear_fr, wear_rl, wear_rr]);
object!(RideHeightAnalysisResult; [avg_fl_mm, avg_fr_mm, avg_rl_mm, avg_rr_mm, min_fl_mm, min_fr_mm, min_rl_mm, min_rr_mm, bottoming_pct, rake_mm]);
object!(TyreSurfaceAnalysisResult; [wheels]);
object!(WheelSurfaceData; [wheel, inner_temp, center_temp, outer_temp, overall_temp, pressure, diagnosis]);
object!(DrivingMetricsResult; [full_throttle_pct, coasting_pct, braking_pct, max_speed, avg_speed]);
object!(SectorAnalysisResult; [best_sector1, avg_sector1, best_sector2, avg_sector2, best_sector3, avg_sector3, theoretical_best, time_loss_sector1, time_loss_sector2, time_loss_sector3]);
object!(CornerAnalysisResult; [corners, worst_corners, combined_lap_time, combined_gain, combined_laps, combined_most_corner, combined_most_gain]);
object!(CornerData; [corner_number, passes, avg_entry_speed, avg_apex_speed, avg_exit_speed, avg_min_speed, best_apex_time, avg_apex_time, avg_brake_distance, avg_brake_pressure, avg_trail_braking, avg_max_steering, time_loss, findings]);
object!(SafetyMetricsResult; [surface_known, damage_comparable, off_track_pct, off_track_events, crash_count, crashes_per_hour, damage_total, valid_laps_pct]);
object!(BrakeTemperatureResult; [avg_fl, avg_fr, avg_rl, avg_rr, max_fl, max_fr, max_rl, max_rr]);
object!(FuelAnalysisResult; [fuel_start, fuel_end, fuel_per_lap, fuel_used_total, is_wet]);
object!(LocalDriverRatings; [safety_rating, safety_class, total_xp, xp_level, sessions_completed, total_laps, total_drive_time_hours, tracks_driven, cars_driven, personal_bests_json]);
object!(SetupAdviceResult; [categories, priority_recommendations, narrative, track, car, is_wet]);
object!(SetupCategory; [category, status, current_values, recommendations]);
object!(SetupRecommendation; [severity, text, detail, category, adjustments]);
object!(SetupAdjustment; [setting, direction, label]);
object!(CoachReport; [summary, system_prompt, persona]);
object!(PersonalBenchmark; [best_lap, avg_lap, median_lap, p10_lap, p25_lap, p75_lap, p90_lap, std_dev, total_sessions, total_valid_laps]);
object!(PersonalCornerBenchmark; [corner_number, total_passes, avg_entry_speed, best_entry_speed, avg_min_speed, best_min_speed, avg_exit_speed, best_exit_speed, avg_brake_distance, best_brake_distance, trail_braking_pct]);
object!(CommunityBenchmark; [best_lap, avg_lap, median_lap, p10_lap, p25_lap, p75_lap, p90_lap, unique_drivers, total_valid_laps, player_percentile]);
object!(CornerAnalysis; [corner_number, average_time, best_time, worst_time, time_variance, time_lost_vs_best, average_brake_point, brake_point_variance, optimal_brake_point, brake_point_delta, primary_issue, suggestion, screenshot_ids, best_lap_apex_gear, gear_mismatch, gear_advice, best_lap_entry_speed, best_lap_min_speed, best_lap_exit_speed, exit_speed_delta_vs_best, exit_speed_trend]);
object!(Corner; [corner_number, entry_distance, apex_distance, exit_distance, typical_brake_point, direction, corner_type, corner_name, is_overtaking_spot]);
object!(NightProposalSet; [date, debrief, points, texts, observations]);
object!(NightPoint; [game, track, car, point, why]);
object!(NightProposal; [id, date, coach, trigger, lang, current, proposed, why]);

impl Dump for LocalRatingHistoryEntry {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        // (the moment a rating was saved is the clock's)
        struct Now;
        impl Dump for Now {
            fn dump(&self, w: &mut Vec<String>, path: &str) {
                w.push(format!("{path} = <now>"));
            }
        }
        members!(w, path, self; [session_id, safety_rating, safety_class, session_sr, xp_earned, total_xp, xp_level], "createdat" => Now);
    }
}

impl Dump for CarSetupPicture {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        members!(w, path, self; [
            wheels, brake_bias, wing_front, wing_rear, setup_ride_front_mm, setup_ride_rear_mm, ride_front_mm,
            ride_rear_mm, ride_front_min_mm, ride_rear_min_mm, bottoming_pct, traction_control, anti_lock, marks,
        ], "rakemm" => self.rake_mm(), "hastopview" => self.has_top_view(), "hassideview" => self.has_side_view(),
           "hasanything" => self.has_anything());
    }
}

impl Dump for CarSetupWheel {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        members!(w, path, self; [setup_pressure_bar, hot_pressure_bar, left_temp, middle_temp, right_temp, wear_pct, brake_temp],
            "hastemps" => self.has_temps(), "hasanything" => self.has_anything());
    }
}

impl Dump for CarSetupMark {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        members!(w, path, self; [severity, direction, label], "rank" => self.rank());
    }
}

/// `G.PassOf`: what the detection measured of a pass.
struct PassOf<'a>(&'a CornerPassData);

impl Dump for PassOf<'_> {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        members!(w, path, self.0; [
            lap_number, corner_number, entry_time, exit_time, brake_point_distance, max_brake_pressure, entry_speed,
            min_speed, exit_speed, max_steering, trail_braking, throttle_on_apex, coasting_duration, entry_gear, apex_gear,
            exit_gear, screenshot_brake_id, screenshot_exit_id,
        ]);
    }
}

/// `G.LayoutOf`.
struct LayoutOf<'a>(&'a TrackLayout);

impl Dump for LayoutOf<'_> {
    fn dump(&self, w: &mut Vec<String>, path: &str) {
        members!(w, path, self.0; [track_name, track_variation, track_length, laps_analyzed, corners]);
    }
}

/// `G.Corners`.
fn dump_corners(w: &mut Vec<String>, path: &str, corners: Option<&SessionCorners>) {
    let Some(c) = corners else {
        w.push(format!("{path} = n"));
        return;
    };
    w.push(format!(
        "{path} = {} {} {} {} turns {} runs {}",
        text(&c.game),
        text(&c.track),
        text(&c.variation),
        f(c.length),
        c.map.turns.len(),
        c.runs.len()
    ));
    for r in &c.runs {
        w.push(format!(
            "{path}.run = {} {} {} {} {} {} {} {} {} {} {} {} {} {} {} {}",
            r.turn_number,
            r.lap,
            i32::from(r.valid()),
            r.invalid_reason().unwrap_or_else(|| "-".to_string()),
            i32::from(r.towed),
            f(r.tech_time()),
            f(r.corner_time),
            f(r.exit_time),
            opt(r.brake_point),
            f(r.peak_brake),
            opt(r.brake_release),
            opt(r.turn_in),
            f(r.min_speed),
            f(r.entry_speed),
            f(r.exit_speed),
            r.apex_gear
        ));
    }
    match &c.combined {
        None => w.push(format!("{path}.combined = n")),
        Some(lap) => w.push(format!(
            "{path}.combined = {} {} {} {} {} {} {}",
            f(lap.lap_time),
            f(lap.best_lap_time()),
            f(lap.gain()),
            lap.laps,
            lap.laps_used(),
            i32::from(lap.thin()),
            lap.pieces.len()
        )),
    }
    w.push(match c.combined_most() {
        Some((turn, seconds)) => format!("{path}.most = {} {}", turn.number, f(seconds)),
        None => format!("{path}.most = n"),
    });
}

/// `G.Samples`.
fn dump_samples(w: &mut Vec<String>, path: &str, samples: Option<&Vec<CoachSample>>) {
    let Some(samples) = samples else {
        w.push(format!("{path} = n"));
        return;
    };
    w.push(format!("{path}.len = i:{}", samples.len()));
    for s in samples {
        w.push(format!(
            "{path} = {} {} {} {} {} {} {} {} {} {} {}",
            f(s.lap_distance),
            f(s.lap_time),
            f(s.speed),
            f(s.throttle),
            f(s.brake),
            f(s.steering),
            s.gear,
            f(s.x),
            f(s.z),
            i32::from(s.lap_invalidated),
            i32::from(s.in_pit)
        ));
    }
}

// ── The sessions ────────────────────────────────────────────────────────────

#[test]
fn every_session_is_analysed_rated_advised_and_written_up_as_the_csharp_does() {
    let (_folder, store) = csharp_database("analysis");
    let texts = english();
    let analyzer = PostSessionAnalyzer::new(&store, &texts);
    let calc = LocalRatingCalculator::new(&store, &texts);
    let advisor = LocalSetupAdvisor::new(&texts);
    let formatter = CoachReportFormatter::new(&texts, None);
    let community = CommunitySetupBenchmark {
        avg_wing_rear: Some(12.4),
        avg_brake_bias: Some(53.5),
        avg_traction_control: Some(6.5),
        unique_drivers: 9,
        ..CommunitySetupBenchmark::default()
    };
    for id in [1i64, 2, 3, 4, 5, 6, 99] {
        let mut w = Vec::new();
        let a = analyzer.analyze_session(id).expect("the analysis");
        a.dump(&mut w, "analysis");
        calc.calculate_session_safety_rating(&a).dump(&mut w, "sr");
        let (xp, breakdown) = calc.calculate_session_xp(&a).expect("the XP");
        xp.dump(&mut w, "xp");
        breakdown.dump(&mut w, "xp_breakdown");
        if a.has_data {
            calc.update_driver_ratings(id, &a, calc.calculate_session_safety_rating(&a), xp).expect("the ratings").dump(&mut w, "ratings");
        }
        let advice = advisor.diagnose(&a, None);
        advice.dump(&mut w, "advice");
        advisor.diagnose(&a, Some(&community)).dump(&mut w, "advice_community");
        for persona in ["jack", "Carlo", "FRED", "Max"] {
            formatter.format_for_persona(persona, &a).dump(&mut w, &format!("report.{persona}"));
        }
        CarSetupPicture::build(&a, Some(&advice)).dump(&mut w, "picture");
        CarSetupPicture::build(&a, None).dump(&mut w, "picture_plain");
        dump_corners(&mut w, "corners", SessionCorners::measure(&store, id as i32).as_ref());
        assert_same_lines(&format!("session {id}"), &section(&format!("session {id}")), &w);
    }

    let mut w = Vec::new();
    calc.get_current_ratings().dump(&mut w, "current");
    calc.get_rating_history().dump(&mut w, "history");
    assert_same_lines("ratings", &section("ratings"), &w);

    let mut w = Vec::new();
    let bench = LocalBenchmarkEngine::new(&store, None);
    for (track, car, game) in
        [(TRACK, CAR, AMS2), (TRACK, CAR, ""), (TRACK, "Hypercar X", "Le Mans Ultimate"), (TRACK, CAR, "rFactor"), ("Nowhere", CAR, "")]
    {
        bench.calculate_personal_benchmark(track, car, game).unwrap().dump(&mut w, &format!("personal[{track}|{car}|{game}]"));
        bench.calculate_personal_corner_benchmarks(track, car, game).unwrap().dump(&mut w, &format!("corners[{track}|{car}|{game}]"));
    }
    let merged = bench.get_merged_benchmark(TRACK, CAR, AMS2);
    merged.personal.as_ref().map(|p| p.best_lap).dump(&mut w, "merged.personal.bestlap");
    merged.community.dump(&mut w, "merged.community");
    assert_same_lines("benchmarks", &section("benchmarks"), &w);
}

// ── The old corner detection ────────────────────────────────────────────────

#[test]
fn the_corner_detection_learns_the_track_and_the_analysis_speaks_as_the_csharp_does() {
    // The frames of session 1, as the C# store saved them
    let (_source, recorded) = csharp_database("detection-frames");
    let conn = recorded.create_read_connection().unwrap();
    let mut frames: Vec<TelemetryData> = Vec::new();
    {
        let mut read = conn
            .prepare("SELECT lap, lap_distance, lap_time, speed, throttle, brake, steering, gear FROM telemetry WHERE session_id = 1 ORDER BY id")
            .unwrap();
        let mut rows = read.query([]).unwrap();
        while let Some(r) = rows.next().unwrap() {
            let float = |i: usize| r.get::<_, f64>(i).unwrap() as f32;
            frames.push(TelemetryData {
                game_state: GameState::IngamePlaying,
                session_state: SessionState::Practice,
                laps_completed: r.get(0).unwrap(),
                lap_distance: float(1),
                current_lap_time: float(2),
                speed: float(3),
                throttle: float(4),
                brake: float(5),
                steering: float(6),
                gear: r.get(7).unwrap(),
                ..TelemetryData::default()
            });
            assert!(frames.len() < 100_000);
        }
    }
    let length: f32 = conn.query_row("SELECT track_length FROM sessions WHERE id = 1", [], |r| r.get::<_, f64>(0)).unwrap() as f32;
    drop(conn);

    // Driven again into a database of the port's own
    let folder = TempFolder::new("detection");
    let store = LocalTelemetryStore::new();
    assert!(store.initialize(Some(&folder.text())), "{:?}", store.last_init_error());
    store.start_session(TRACK, CAR, "Practice", Some(LAYOUT), None, length, Some(AMS2), None, None, None, None).unwrap();
    let texts = english();
    let mut detection = CornerDetectionService::new(&store);
    let mut analysis = CornerAnalysisEngine::new(&store, &texts);
    let mut w = Vec::new();
    let mut learned = |w: &mut Vec<String>, layout: Option<TrackLayout>| {
        let Some(layout) = layout else { return };
        LayoutOf(&layout).dump(w, "learned");
        let messages = analysis.analyze_corners(&layout, "Andre").unwrap();
        analysis.current_analysis().dump(w, "analysis");
        analysis.focus_corners().dump(w, "focus");
        analysis.analysis_ready().dump(w, "ready");
        messages.dump(w, "messages");
    };
    detection.start_session(TRACK, LAYOUT, length).unwrap();
    let mut last_lap = 0;
    for frame in &frames {
        if frame.laps_completed != last_lap {
            let layout = detection.on_lap_completed(frame.laps_completed).unwrap();
            learned(&mut w, layout);
            last_lap = frame.laps_completed;
        }
        if let Some(pass) = detection.process_telemetry(frame) {
            PassOf(&pass).dump(&mut w, "pass");
        }
    }
    let layout = detection.on_lap_completed(last_lap + 1).unwrap();
    learned(&mut w, layout);
    detection.is_learning().dump(&mut w, "learning");
    assert_same_lines("corner detection", &section("corner detection"), &w);
}

// ── How .NET writes and sorts ───────────────────────────────────────────────

/// The two sides of a line "input => output".
fn sides(line: &str) -> (&str, &str) {
    line.rsplit_once(" => ").expect("a line with an arrow")
}

#[test]
fn numbers_are_written_as_dotnet_writes_them() {
    let ours: Vec<String> = section("floats")
        .iter()
        .map(|line| {
            let (input, _) = sides(line);
            let v = float_of(input);
            format!(
                "{input} => {}|{}|{}|{}|{}|{}|{}|{}",
                fixed(v, 0),
                fixed(v, 1),
                fixed(v, 2),
                fixed(v, 3),
                custom_f32(v, 1, 3, 3),
                custom_f32(v, 2, 3, 3),
                signed_one_decimal(v),
                float_text(v)
            )
        })
        .collect();
    assert_same_lines("floats", &section("floats"), &ours);

    let ours: Vec<String> = section("doubles")
        .iter()
        .map(|line| {
            let (input, _) = sides(line);
            let v = match input {
                "d:nan" => f64::NAN,
                _ => f64::from_bits(u64::from_str_radix(input.strip_prefix("d:").unwrap(), 16).unwrap()),
            };
            format!("{input} => {}|{}|{}", custom_f64(v, 1, 0, 0), custom_f64(v, 1, 0, 1), custom_f64(v, 1, 0, 2))
        })
        .collect();
    assert_same_lines("doubles", &section("doubles"), &ours);

    let ours: Vec<String> =
        section("times").iter().map(|line| format!("{} => {}", sides(line).0, format_time(float_of(sides(line).0)))).collect();
    assert_same_lines("times", &section("times"), &ours);

    let ours: Vec<String> = section("pressure")
        .iter()
        .map(|line| format!("{} => {}", sides(line).0, f(pressure_bar(float_of(sides(line).0)))))
        .collect();
    assert_same_lines("pressure", &section("pressure"), &ours);
}

#[test]
fn a_list_is_sorted_and_a_text_filled_in_as_dotnet_does() {
    let ours: Vec<String> = section("sort")
        .iter()
        .map(|line| {
            let (input, _) = sides(line);
            let mut list: Vec<(i32, usize)> = input.split(',').map(|k| k.parse::<i32>().unwrap()).zip(0..).collect();
            dotnet_sort(&mut list, &|a, b| a.0.cmp(&b.0));
            format!("{input} => {}", list.iter().map(|x| x.1.to_string()).collect::<Vec<_>>().join(","))
        })
        .collect();
    assert_same_lines("sort", &section("sort"), &ours);

    let ours: Vec<String> = section("format")
        .iter()
        .map(|line| {
            let (input, _) = sides(line);
            let mut words = input.split(" | ");
            let template = unescape(words.next().unwrap());
            let values: Vec<TextArg> = words
                .filter(|word| !word.is_empty())
                .map(|word| match word.strip_prefix("i:") {
                    Some(n) => TextArg::Int(n.parse().unwrap()),
                    None => TextArg::Text(unescape(word)),
                })
                .collect();
            format!("{input} => {}", text(&string_format(&template, &values).unwrap_or_else(|| "!format".to_string())))
        })
        .collect();
    assert_same_lines("format", &section("format"), &ours);

    let field = CommunityBenchmark { p10_lap: 90.0, p25_lap: 92.0, median_lap: 95.0, p75_lap: 99.0, p90_lap: 104.0, ..CommunityBenchmark::default() };
    let flat = CommunityBenchmark { p10_lap: 90.0, p25_lap: 92.0, median_lap: 92.0, p75_lap: 92.0, p90_lap: 95.0, ..CommunityBenchmark::default() };
    let ours: Vec<String> = section("percentile")
        .iter()
        .map(|line| {
            let (input, _) = sides(line);
            let result = match input {
                "none" => calculate_percentile(95.0, &CommunityBenchmark::default()),
                "flat" => calculate_percentile(92.0, &flat),
                best => calculate_percentile(float_of(best), &field),
            };
            format!("{input} => {}", result.map_or("n".to_string(), |p| format!("i:{p}")))
        })
        .collect();
    assert_same_lines("percentile", &section("percentile"), &ours);
}

#[test]
fn a_setup_value_is_shown_as_the_csharp_shows_it() {
    let ours: Vec<String> = section("setup values")
        .iter()
        .map(|line| {
            let (input, _) = sides(line);
            let shown = match input.split_once(" | ") {
                Some((name, json)) => {
                    let value: serde_json::Value = serde_json::from_str(&unescape(json)).unwrap();
                    super::setup_value_display::format(&unescape(name), &value)
                }
                // A value of the advisor's own table
                None => {
                    let value = match input.strip_prefix("i:") {
                        Some(n) => SetupValue::Int(n.parse().unwrap()),
                        None => SetupValue::Float(float_of(input)),
                    };
                    super::setup_value_display::format("avg_front", &value.to_json())
                }
            };
            format!("{input} => {}", text(&shown))
        })
        .collect();
    assert_same_lines("setup values", &section("setup values"), &ours);
}

// ── The night's files ───────────────────────────────────────────────────────

#[test]
fn the_nights_proposals_are_read_as_the_csharp_reads_them() {
    let mut w = Vec::new();
    let night = NightProposalStore::new(Some(&testdata("night")));
    night.available().dump(&mut w, "available");
    night.all().dump(&mut w, "all");
    NightProposalStore::new(Some(&testdata("night").join("absent"))).all().dump(&mut w, "missing");
    let cases: [(&[&str], &str, &str); 4] = [
        (&["Eerste.", "{0}. {1} op de rem.", "Derde."], "{0}. {1} op de rem.", "{0}. Rem {1}."),
        (&["Eerste."], "{0}. {1} op de rem.", "{0}. Rem {1}."),
        (&[" Twee keer. ", "Twee keer."], "Twee keer.  ", "  Eén keer. "),
        (&[], "x", "y"),
    ];
    for (lines, current, proposed) in cases {
        let lines: Vec<String> = lines.iter().map(|l| l.to_string()).collect();
        NightProposalStore::apply(&lines, current, proposed).dump(&mut w, "apply");
    }
    assert_same_lines("night", &section("night"), &w);
}

#[test]
fn the_reference_laps_are_read_as_the_csharp_reads_them() {
    let folder = testdata("reference");
    let reference = ReferenceLapStore::new(Some(&folder));
    // The track's length, as the generator's ring has it: the one the samples were asked for
    let golden = section("reference");
    let lengths: Vec<f32> = {
        let mut seen: Vec<String> = Vec::new();
        for line in &golden {
            if let Some(rest) = line.strip_prefix("samples[GP|") {
                let word = rest.split(']').next().unwrap().to_string();
                if word.starts_with("f:") && !seen.contains(&word) {
                    seen.push(word);
                }
            }
        }
        seen.iter().map(|word| float_of(word)).collect()
    };
    assert_eq!(lengths.len(), 3);
    let ring = lengths[0];

    let mut w = Vec::new();
    reference.all().iter().map(|i| i.file.clone()).collect::<Vec<_>>().dump(&mut w, "all");
    for layout in [LAYOUT, "Clock", "Backwards", "Gone", "Broken", "Pointless"] {
        let info = reference.find(AMS2, TRACK, layout, CAR).expect("the lap of the index");
        let lap = reference.load(&info);
        lap.as_ref().map(|l| l.points.len() as i32).dump(&mut w, &format!("load[{layout}].points"));
        if let Some(lap) = &lap {
            for length in &lengths {
                let samples = RivalLap::samples(&lap.points, info.lap_time, *length);
                dump_samples(&mut w, &format!("samples[{layout}|{}]", f(*length)), samples.as_ref());
            }
            dump_samples(&mut w, &format!("samples[{layout}|no time]"), RivalLap::samples(&lap.points, 0.0, ring).as_ref());
        }
        w.push(format!(
            "ideal[{layout}] = {}",
            reference.load_ideal(&info).map_or("n".to_string(), |ideal| format!(
                "{} {} {} {} {} {} {}",
                f(ideal.lap_time),
                f(ideal.quick_lap_time),
                f(ideal.level),
                ideal.trust,
                f(ideal.track_length),
                ideal.corners.len(),
                ideal.points()
            ))
        ));
        w.push(format!(
            "combined[{layout}] = {}",
            reference.load_combined(&info).map_or("n".to_string(), |lap| format!(
                "{} {} {} {} {} {} {} {} {}",
                f(lap.lap_time),
                f(lap.best_lap_time),
                lap.drivers,
                lap.drivers_used,
                lap.laps,
                lap.trust,
                f(lap.track_length),
                lap.pieces.len(),
                lap.points()
            ))
        ));
    }
    for (game, track, layout) in [
        (AMS2, TRACK, LAYOUT),
        ("automobilista 2", " testring ", "gp"),
        (AMS2, TRACK, "Outside"),
        (AMS2, TRACK, "Elders"),
        (AMS2, "Eenbaan", "Welke dan ook"),
        (AMS2, "Weg", ""),
        (AMS2, "", LAYOUT),
        ("LMU", TRACK, LAYOUT),
    ] {
        w.push(format!(
            "verdicts[{game}|{track}|{layout}] = {}",
            reference.load_track_verdicts(game, track, layout).map_or("n".to_string(), |v| format!(
                "{} {} {} {} {} {} {} {} {}",
                v.game,
                v.track,
                v.variation,
                f(v.track_length),
                v.laps,
                v.lost,
                v.drivers,
                v.four_kept,
                v.four_lost
            ))
        ));
    }
    let none = ReferenceLapStore::new(Some(&folder.join("absent")));
    w.push(format!("verdicts[no folder] = {}", if none.load_track_verdicts(AMS2, TRACK, LAYOUT).is_none() { "n" } else { "?" }));
    assert_same_lines("reference", &golden, &w);
}

// ── What the golden file does not hold ──────────────────────────────────────

#[test]
fn the_knowledge_of_a_coach_follows_the_session() {
    use super::stand_ins::testing::KeyTexts;
    use super::stand_ins::KnowledgeSource;

    struct Topics;
    impl KnowledgeSource for Topics {
        fn multi_topic_context(&self, persona: &str, topics: &[String]) -> String {
            format!("{persona}: {}", topics.join(","))
        }
    }
    let formatter = CoachReportFormatter::new(&KeyTexts, Some(&Topics));
    let mut a = SessionAnalysis { has_data: true, game_name: AMS2.to_string(), ..SessionAnalysis::default() };
    let prompt = |a: &SessionAnalysis, persona: &str| formatter.format_for_persona(persona, a).system_prompt;
    assert_eq!(
        prompt(&a, "Jack"),
        "coach.report.jack.system_promptcoach.report.domain_knowledge_headerJack: braking,racing_line,consistency,telemetry_analysis,ams2_specifics,assetto_corsa_specifics"
    );
    a.safety_metrics = Some(SafetyMetricsResult { crash_count: 1, ..SafetyMetricsResult::default() });
    a.lap_time_trend_seconds = 0.5;
    assert!(prompt(&a, "jack").contains("consistency,car_control,mental_framework,telemetry_analysis"));
    a.fuel_analysis = Some(FuelAnalysisResult { fuel_per_lap: 2.0, ..FuelAnalysisResult::default() });
    a.tyre_surface_analysis = Some(TyreSurfaceAnalysisResult {
        wheels: vec![WheelSurfaceData { inner_temp: 50.0, center_temp: 55.0, outer_temp: 52.0, ..WheelSurfaceData::default() }],
    });
    assert!(prompt(&a, "CARLO").ends_with(
        "CARLO: dampers,springs,anti_roll_bars,aero_balance,brake_setup,tire_management,endurance_strategy,telemetry_analysis,ams2_specifics,assetto_corsa_specifics"
    ));
    assert!(prompt(&a, "fred").ends_with("fred: track_guides,ams2_specifics,assetto_corsa_specifics,telemetry_analysis"));
    a.game_name = "DiRT Rally 2.0".to_string();
    assert!(prompt(&a, "jack").ends_with(",rally"));
    assert!(prompt(&a, "Carlo").ends_with(",rally_setup"));
    a.game_name = "BeamNG.drive".to_string();
    assert!(prompt(&a, "jack").ends_with(",drifting"));
    // Someone who is no coach gets Jack's write-up and no topics of his own
    assert_eq!(prompt(&a, "Max"), "coach.report.jack.system_promptcoach.report.domain_knowledge_headerMax: ");
    assert_eq!(formatter.format_for_persona("jack", &SessionAnalysis::default()).summary, "coach.report.no_data");
}
