//! The golden files of `testdata/` (made by `testdata/generator` from the real C# classes) against the port: the
//! tracker on a watched replay and on a live race, the replay clock, review, solo commentary and coach session, the
//! recorder with the database it writes, the reader that plays a recording back, the chat context, the track
//! geometry, and the debug and research recordings. See `testdata/README.md`.

use std::cell::{Cell, RefCell};
use std::collections::{HashMap, VecDeque};
use std::io::Read;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use std::sync::Arc;

use pitcrew_core::models::{
    GameState, ParticipantData, RaceState, SessionState, TelemetryData, TrackLimitTelemetry, Vec3,
};
use pitcrew_core::shared_memory::TelemetryReader;

use crate::api::wire::base64_decode;
use crate::commentary::{text, Air, PhraseValue};
use crate::storage::{DateTime, LocalTelemetryStore};

use super::codec::{Decoder, Encoder};
use super::debug_recorder::{AppDiagnostics, DebugRecorder};
use super::fred_replay_tests::TestBook;
use super::participant_tracker::{NoEvents, ParticipantTracker};
use super::race_data_summarizer::RaceDataSummarizer;
use super::replay::replay_frame_clock::ReplayFrameClock;
use super::replay::{
    RecordedSessionReader, ReplayCoachSession, ReplayDrivingReview, ReplayMode, ReplaySoloCommentary,
};
use super::session_recorder::{RecorderHooks, SessionRecorder};
use super::stand_ins::Localizer;
use super::tape::{f32_of, f64_of, hex, opt_hex, run_tape, TapeOps, TrackerSide};
use super::track_limits::{Ams2TrackGeometry, Ams2TrackGeometryService, TrackResearchRecorder};

fn path(name: &str) -> String {
    format!("{}/src/race/testdata/{name}", env!("CARGO_MANIFEST_DIR"))
}

fn unzip(name: &str) -> Vec<u8> {
    let path = path(&format!("{name}.gz"));
    let file = std::fs::File::open(&path).unwrap_or_else(|e| panic!("{path}: {e}"));
    let mut data = Vec::new();
    flate2::read::GzDecoder::new(file)
        .take(64 << 20)
        .read_to_end(&mut data)
        .unwrap_or_else(|e| panic!("{path}: {e}"));
    data
}

/// A file of `testdata`, gzipped (`name.gz`) or plain.
fn testdata(name: &str) -> String {
    if Path::new(&path(&format!("{name}.gz"))).exists() {
        return String::from_utf8(unzip(name)).expect("UTF-8");
    }
    let path = path(name);
    std::fs::read_to_string(&path).unwrap_or_else(|e| panic!("{path}: {e}"))
}

/// A folder of this test's own under the system's temp folder, gone when the guard drops.
struct TempDir(PathBuf);

impl TempDir {
    fn new(tag: &str) -> TempDir {
        let nanos = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)
            .map(|d| d.as_nanos())
            .unwrap_or(0);
        let dir = std::env::temp_dir().join(format!(
            "pitcrew-race-test-{tag}-{}-{nanos}",
            std::process::id()
        ));
        std::fs::create_dir_all(&dir).expect("a temp folder");
        TempDir(dir)
    }
}

impl Drop for TempDir {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.0);
    }
}

fn bit(b: bool) -> &'static str {
    if b {
        "1"
    } else {
        "0"
    }
}

fn hex64(v: f64) -> String {
    format!("{:016x}", v.to_bits())
}

fn opt_hex64(v: Option<f64>) -> String {
    v.map(hex64).unwrap_or_else(|| "-".to_string())
}

/// What the port made, to be met by the golden file's lines in order.
#[derive(Clone, Default)]
struct Made(Rc<RefCell<VecDeque<String>>>);

impl Made {
    fn push(&self, line: String) {
        self.0.borrow_mut().push_back(line);
    }

    fn expect(&self, number: usize, want: &str) {
        let got = self.0.borrow_mut().pop_front();
        assert_eq!(
            got.as_deref(),
            Some(want),
            "golden line {number}: the C# (right) and Rust (left) differ"
        );
    }

    fn empty(&self, number: usize) {
        assert!(
            self.0.borrow().is_empty(),
            "before golden line {number} Rust made more: {:?}",
            self.0.borrow().front()
        );
    }
}

// ═══════════════════════════════════════════════════════════════
// The tracker on a watched replay and on a live race
// ═══════════════════════════════════════════════════════════════

struct FieldOps {
    side: TrackerSide,
    time: Rc<Cell<f64>>,
    dt: f64,
    order: Vec<String>,
    queries: usize,
}

impl TapeOps for FieldOps {
    fn side(&mut self) -> &mut TrackerSide {
        &mut self.side
    }

    fn update(&mut self, frame: &TelemetryData) {
        self.side.update(frame, &mut NoEvents);
    }

    fn play(&mut self, p: &[&str]) {
        let tracker = self.side.tracker.clone();
        match (p[0], p.get(1).copied()) {
            ("+", Some(steps)) => {
                for _ in 0..steps.parse::<u32>().expect("steps") {
                    self.time.set(self.time.get() + self.dt);
                }
            }
            ("U", None) => {}
            ("Q", Some("field")) => {
                let field: Vec<String> = tracker
                    .field()
                    .iter()
                    .map(|d| {
                        format!(
                            "{}:{}:{}:{}",
                            d.name,
                            d.position,
                            d.class_position,
                            bit(d.is_player)
                        )
                    })
                    .collect();
                assert_eq!(format!("Q\tfield\t{}", field.join("|")), p.join("\t"));
            }
            ("Q", Some("gaps")) => {
                self.order = p[2].split('|').map(str::to_string).collect();
                let gaps: Vec<String> = self
                    .order
                    .windows(2)
                    .map(|pair| opt_hex(tracker.gap_between(&pair[0], &pair[1])))
                    .collect();
                assert_eq!(
                    format!("Q\tgaps\t{}\t{}", p[2], gaps.join(",")),
                    p.join("\t")
                );
            }
            ("Q", Some("why")) => {
                let why = tracker.why_lost_places(self.order.iter().map(String::as_str));
                assert_eq!(why.as_deref().unwrap_or("-"), p[2], "why the places were lost");
            }
            ("Q", Some("names")) => {
                let name = |n: &str| tracker.get(n).map(|d| d.name).unwrap_or_else(|| "-".to_string());
                let made = format!(
                    "Q\tnames\t{}{}{}\t{}\t{}\t{}\t{}\t{}",
                    bit(tracker.same_vehicle("Driver C", "Relief C")),
                    bit(tracker.same_vehicle("Driver A", "Driver A2")),
                    bit(tracker.same_vehicle("Driver A", "Driver B")),
                    name("Driver C"),
                    name("Relief C"),
                    tracker
                        .get("Twin")
                        .map(|d| d.vehicle_id)
                        .unwrap_or_else(|| "-".to_string()),
                    tracker.player_name(),
                    bit(tracker.is_race())
                );
                assert_eq!(made, p.join("\t"));
            }
            other => panic!("tape op {other:?}"),
        }
        if p[0] == "Q" {
            self.queries += 1;
        }
    }
}

fn field(name: &str) {
    let tape = testdata(&format!("{name}.tape"));
    let config = tape.lines().next().expect("a tape");
    let setting = |key: &str| {
        config
            .split('\t')
            .find_map(|part| part.strip_prefix(key).and_then(|v| v.strip_prefix('=')))
            .unwrap_or_else(|| panic!("CFG without {key}"))
    };
    let time = Rc::new(Cell::new(0.0));
    let clock = time.clone();
    let tracker = Rc::new(ParticipantTracker::with_clock(Rc::new(move || clock.get())));
    tracker.set_infer_retirement_when_missing(setting("watched") != "1");
    let mut ops = FieldOps {
        side: TrackerSide::new(tracker),
        time,
        dt: f64_of(setting("dt")),
        order: Vec::new(),
        queries: 0,
    };
    let count = run_tape(name, &tape, &path(&format!("{name}.frames")), &mut ops);
    assert!(count.updates == 900 && count.tracker_lines > 2000, "{name}: {} lines", count.tracker_lines);
    assert!(ops.queries > 1500 && ops.side.events > 10, "{name}: {} events", ops.side.events);
}

#[test]
fn the_tracker_on_a_watched_replay_with_driver_changes_and_missing_rows() {
    field("field_watched");
}

#[test]
fn the_tracker_on_a_live_race_with_a_car_that_disappears() {
    field("field_live");
}

// ═══════════════════════════════════════════════════════════════
// Watching a replay
// ═══════════════════════════════════════════════════════════════

/// The generator's air: free six seconds after a line.
struct TestAir {
    made: Made,
    time: Rc<Cell<f64>>,
    last: Cell<f64>,
}

impl Air for TestAir {
    fn is_clear(&self) -> bool {
        self.time.get() - self.last.get() >= 6.0
    }

    fn say(&self, text: &str, persona: &str, trigger: &str) -> bool {
        self.last.set(self.time.get());
        self.made.push(format!("say\t{persona}\t{trigger}\t{text}"));
        true
    }
}

enum Section {
    None,
    Clock(ReplayFrameClock),
    Review(ReplayDrivingReview, usize),
    Solo(ReplaySoloCommentary),
    Session(Box<ReplayCoachSession>, usize),
}

#[test]
fn watching_a_replay_the_clock_the_review_the_solo_commentary_and_the_session() {
    let golden = testdata("replay.golden");
    let made = Made::default();
    let time = Rc::new(Cell::new(0.0));
    let stops = Rc::new(Cell::new(0));
    let mut decoder = Decoder::default();
    let mut section = Section::None;
    let mut sections = 0;
    let air = |made: &Made, time: &Rc<Cell<f64>>| {
        Rc::new(TestAir {
            made: made.clone(),
            time: time.clone(),
            last: Cell::new(-999.0),
        })
    };
    for (number, line) in golden.lines().enumerate() {
        let number = number + 1;
        let p: Vec<&str> = line.split('\t').collect();
        match p[0] {
            "clock" | "review" | "solo" | "session" => {
                made.empty(number);
                decoder = Decoder::default();
                time.set(0.0);
                sections += 1;
                section = match p[0] {
                    "clock" => Section::Clock(ReplayFrameClock::new()),
                    "review" => Section::Review(ReplayDrivingReview::new(), 0),
                    "solo" => Section::Solo(ReplaySoloCommentary::new(
                        Rc::new(TestBook::new(41)),
                        air(&made, &time),
                    )),
                    _ => {
                        ReplayMode::start(1);
                        let stops = stops.clone();
                        let mut session = ReplayCoachSession::new(
                            Rc::new(TestBook::new(51)),
                            air(&made, &time),
                            Box::new(move || stops.set(stops.get() + 1)),
                        );
                        let wall = time.clone();
                        session.wall_clock = Rc::new(move || wall.get());
                        session.corner_name = Some(Rc::new(|d: f32| {
                            if d > 1000.0 && d < 1200.0 { "Turn 3" } else { "" }.to_string()
                        }));
                        Section::Session(Box::new(session), 0)
                    }
                };
            }
            "in" => match &mut section {
                Section::Clock(clock) => {
                    let frame = decoder.apply_parts(p[2..].iter().copied());
                    let step = clock.read(frame, f64_of(p[1]));
                    made.push(format!(
                        "step\t{:?}\t{}\t{}",
                        step.kind,
                        hex(step.seconds),
                        hex64(clock.elapsed_seconds())
                    ));
                }
                Section::Review(review, i) => {
                    let frame = decoder.apply_parts(p[2..].iter().copied());
                    review.observe(frame, f32_of(p[1]));
                    if *i % 4 == 0 {
                        if let Some(line) = review.take() {
                            made.push(format!("line\t{}\t{}", line.persona, line.trigger));
                        }
                    }
                    *i += 1;
                }
                Section::Solo(solo) => {
                    let now = f64_of(p[1]);
                    time.set(now);
                    let frame = decoder.apply_parts(p[2..].iter().copied());
                    solo.observe(frame, now);
                }
                Section::Session(session, i) => {
                    time.set(f64_of(p[1]));
                    if *i == 1725 {
                        session.manual_viewing = true;
                    }
                    *i += 1;
                    let frame = decoder.apply_parts(p[3..].iter().copied());
                    let mine = session.process(frame, p[2]);
                    made.push(format!(
                        "out\t{}{}{}\t{:?}\t{}\t{}\t{}",
                        bit(mine),
                        bit(session.watching()),
                        bit(session.playing()),
                        session.session(),
                        stops.get(),
                        session.tracker().field().len(),
                        bit(session.commentary().is_some())
                    ));
                }
                Section::None => panic!("golden line {number}: a frame outside a section"),
            },
            "clear" => {
                if let Section::Review(review, _) = &mut section {
                    review.clear_pending();
                }
            }
            "suspend" | "reset" | "nohistory" => {
                if let Section::Solo(solo) = &mut section {
                    match p[0] {
                        "suspend" => solo.suspend(time.get() + 0.5),
                        "reset" => solo.reset(),
                        _ => solo.circuit_history_available = false,
                    }
                }
            }
            "checkfeed" => {
                if let Section::Session(session, _) = &mut section {
                    session.check_feed();
                }
            }
            "stopped" => {
                if let Section::Session(session, _) = &mut section {
                    session.stop();
                }
                made.empty(number);
                assert_eq!(format!("stopped\t{}", stops.get()), line);
            }
            _ => made.expect(number, line),
        }
    }
    made.empty(usize::MAX);
    assert_eq!(sections, 6, "three clocks, the review, the solo commentary, the session");
}

// ═══════════════════════════════════════════════════════════════
// The recorder and the database it writes
// ═══════════════════════════════════════════════════════════════

struct TestHooks(Made);

impl TestHooks {
    fn line(&self, text: String) {
        self.0.push(format!("hook\t{text}"));
    }
}

impl RecorderHooks for TestHooks {
    fn log(&mut self, action: &str, detail: &str) {
        self.line(format!("log\t{action}\t{detail}"));
    }
    fn session_starting(&mut self, _t: &TelemetryData) {
        self.line("starting".to_string());
    }
    fn session_started(&mut self, _t: &TelemetryData, session_id: i32) {
        self.line(format!("started\t{session_id}"));
    }
    fn lap_saved(&mut self, _t: &TelemetryData, stored_lap: i32, valid: bool, first: bool) {
        self.line(format!("lap\t{stored_lap}\t{}\t{}", bit(valid), bit(first)));
    }
    fn lap_count_changed_unsaved(&mut self, t: &TelemetryData) {
        self.line(format!("lapcount\t{}", t.laps_completed));
    }
    fn session_closing(&mut self) {
        self.line("closing".to_string());
    }
    fn session_ending(&mut self, session_id: i32) {
        self.line(format!("ending\t{session_id}"));
    }
    fn session_ended(&mut self, session_id: i32, records: i32) {
        self.line(format!("ended\t{session_id}\t{records}"));
    }
    fn session_cleared(&mut self) {
        self.line("cleared".to_string());
    }
    fn telemetry_saved(&mut self, records: i32) {
        if records % 50 == 1 {
            self.line(format!("saved\t{records}"));
        }
    }
    fn setup_saved(&mut self, _t: &TelemetryData) {
        self.line("setup".to_string());
    }
}

const VOLATILE: [&str; 6] = [
    "started_at",
    "ended_at",
    "timestamp",
    "client_session_id",
    "created_at",
    "updated_at",
];

/// The generator's `Dump`: the rows of a table without the columns that hold the time of the run, each as its
/// changes against the row before.
fn dump(conn: &rusqlite::Connection, table: &str, made: &Made) {
    let mut statement = conn
        .prepare(&format!("SELECT * FROM {table} ORDER BY id"))
        .expect("the table");
    let names: Vec<String> = statement.column_names().iter().map(|n| n.to_string()).collect();
    let mut last: Vec<Option<String>> = vec![None; names.len()];
    let mut rows = statement.query([]).expect("rows");
    while let Some(row) = rows.next().expect("a row") {
        let mut parts = Vec::new();
        for (i, name) in names.iter().enumerate() {
            if VOLATILE.iter().any(|v| v.eq_ignore_ascii_case(name)) {
                continue;
            }
            let text = match row.get_ref(i).expect("a value") {
                rusqlite::types::ValueRef::Null => "~".to_string(),
                rusqlite::types::ValueRef::Integer(n) => n.to_string(),
                rusqlite::types::ValueRef::Real(x) => format!("r{}", hex64(x)),
                rusqlite::types::ValueRef::Text(s) => format!("'{}", String::from_utf8_lossy(s)),
                rusqlite::types::ValueRef::Blob(_) => "?Byte[]".to_string(),
            };
            if last[i].as_deref() == Some(&text) {
                continue;
            }
            parts.push(format!("{name}={text}"));
            last[i] = Some(text);
        }
        made.push(format!("db\t{table}\t{}", parts.join("\t")));
    }
}

fn database_in(dir: &Path) -> PathBuf {
    std::fs::read_dir(dir)
        .expect("the folder")
        .filter_map(|entry| entry.ok().map(|e| e.path()))
        .find(|p| p.extension().is_some_and(|e| e == "db"))
        .expect("a database in the folder")
}

#[test]
fn the_recorder_and_the_database_it_writes() {
    let golden = testdata("recorder.golden");
    let dir = TempDir::new("recorder");
    let store = Arc::new(LocalTelemetryStore::new());
    assert!(store.initialize(dir.0.to_str()), "the store starts");
    let made = Made::default();
    let clock = Rc::new(Cell::new(0.0));
    let mut recorder = SessionRecorder::new(
        store.clone(),
        Box::new(|| "Automobilista 2".to_string()),
        Box::new(TestHooks(made.clone())),
    );
    let (utc, now) = (clock.clone(), clock.clone());
    recorder.utc_now = Box::new(move || utc.get());
    recorder.now = Box::new(move || now.get());
    let mut decoder = Decoder::default();
    let (mut frames, mut dumped, mut forgotten) = (0, false, false);
    for (number, line) in golden.lines().enumerate() {
        let number = number + 1;
        let p: Vec<&str> = line.split('\t').collect();
        match p[0] {
            "in" => {
                made.empty(number);
                clock.set(f64_of(p[1]));
                let t = decoder.apply_parts(p[3..].iter().copied());
                recorder.classify(t, p[2] == "1");
                if recorder.frame(t) {
                    recorder.end_if_in_menu(t);
                }
                recorder.capture_setup_if_due(t);
                recorder.save_telemetry_if_live(t);
                frames += 1;
            }
            "state" => {
                if !forgotten {
                    recorder.forget_session_for_new_game();
                }
                made.push(format!(
                    "state\t{}\t{}\t{}\t{}|{}",
                    recorder.session_id(),
                    recorder.last_lap(),
                    recorder.record_count,
                    recorder.track_name(),
                    recorder.session_type()
                ));
                made.expect(number, line);
            }
            "db" => {
                if !dumped {
                    dumped = true;
                    made.empty(number);
                    let conn = rusqlite::Connection::open_with_flags(
                        database_in(&dir.0),
                        rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY,
                    )
                    .expect("the database");
                    for table in ["sessions", "lap_times", "telemetry"] {
                        dump(&conn, table, &made);
                    }
                }
                made.expect(number, line);
            }
            _ => {
                // after the last frame another game was detected: the hooks of that end come before the state
                if !forgotten && made.0.borrow().is_empty() {
                    forgotten = true;
                    recorder.forget_session_for_new_game();
                }
                made.expect(number, line)
            }
        }
    }
    made.empty(usize::MAX);
    assert!(frames > 600 && dumped && forgotten, "{frames} frames");
}

// ═══════════════════════════════════════════════════════════════
// The reader that plays a recording back, and the chat context
// ═══════════════════════════════════════════════════════════════

/// The C# recorder's database (`testdata/recorded.db.gz`) in a temp folder, under the name the store gives it.
fn recorded(tag: &str) -> (TempDir, PathBuf) {
    let dir = TempDir::new(tag);
    let file = dir.0.join("telemetry.db");
    std::fs::write(&file, unzip("recorded.db")).expect("the database");
    (dir, file)
}

#[test]
fn the_reader_plays_the_recording_back() {
    let golden = testdata("reader.golden");
    let (_dir, file) = recorded("reader");
    let mut reader =
        RecordedSessionReader::new(file.to_str().expect("a path"), &[1, 2, 99, 3]).expect("the recording");
    let mut encoder = Encoder::new();
    let mut made = vec![format!(
        "sessions\t{}\t{}\t{}",
        reader.session_ids().iter().map(|id| id.to_string()).collect::<Vec<_>>().join(","),
        reader.total_frames(),
        reader.game_name()
    )];
    for _ in 0..6000 {
        if reader.finished() {
            break;
        }
        match reader.read_telemetry() {
            Some(t) => made.push(format!(
                "f\t{}\t{}\t{}",
                reader.recorded_at().ticks,
                reader.game_name(),
                encoder.emit(&t)
            )),
            None => made.push("none".to_string()),
        }
    }
    made.push(format!(
        "end\t{}\t{}\t{}",
        bit(reader.finished()),
        reader.frames_read(),
        bit(reader.is_connected())
    ));
    let want: Vec<&str> = golden.lines().collect();
    for (i, (got, want)) in made.iter().zip(&want).enumerate() {
        assert_eq!(got, want, "reader.golden line {}", i + 1);
    }
    assert_eq!(made.len(), want.len());
    assert!(made.len() > 700);
}

/// The English strings of `testdata/strings.txt`, filled in as `L.Get` fills them.
struct TestStrings(HashMap<String, String>);

impl TestStrings {
    fn new() -> TestStrings {
        let mut strings = HashMap::new();
        for line in testdata("strings.txt").lines() {
            if let Some((key, value)) = line.split_once('\t') {
                let value = value
                    .replace("\\\\", "\u{0}")
                    .replace("\\n", "\n")
                    .replace("\\t", "\t")
                    .replace('\u{0}', "\\");
                strings.insert(key.to_string(), value);
            }
        }
        TestStrings(strings)
    }
}

impl Localizer for TestStrings {
    fn get(&self, key: &str, args: &[String]) -> String {
        let Some(template) = self.0.get(key) else {
            return key.to_string();
        };
        if args.is_empty() {
            return template.clone();
        }
        // the date of a session is the PC's (culture and time zone): the generator takes it out
        let values: Vec<PhraseValue> = args
            .iter()
            .map(|a| {
                PhraseValue::Text(if key == "race.session_date" {
                    "<date>".to_string()
                } else {
                    a.clone()
                })
            })
            .collect();
        text::format(template, &values).unwrap_or_else(|| template.clone())
    }
}

#[test]
fn the_chat_context_from_a_recording() {
    let golden = testdata("summarizer.golden").replace("\r\n", "\n");
    let (dir, _file) = recorded("summarizer");
    let store = Arc::new(LocalTelemetryStore::new());
    assert!(store.initialize(dir.0.to_str()), "the store starts");
    let mut summarizer = RaceDataSummarizer::new(store, Rc::new(TestStrings::new()));
    let mut sections = 0;
    let mut rest = golden.as_str();
    while !rest.is_empty() {
        if let Some(live) = rest.strip_prefix("live\t") {
            let (frame, after) = live.split_once('\n').expect("a line");
            let mut decoder = Decoder::default();
            summarizer.set_live_session(decoder.apply(frame), None, None, None);
            rest = after;
            continue;
        }
        let (name, after) = rest
            .strip_prefix("== ")
            .and_then(|r| r.split_once('\n'))
            .expect("a section");
        let (body, after) = after.split_once("\n==\n").expect("the end of a section");
        let made = match name {
            "summary" => summarizer.get_driver_summary(),
            "track" => summarizer.get_driver_summary_for_track("Brands Hatch"),
            "no track" => summarizer.get_driver_summary_for_track("Nowhere"),
            other => summarizer.get_persona_context(
                other
                    .strip_prefix("before ")
                    .or(other.strip_prefix("live "))
                    .expect("a persona"),
            ),
        };
        assert_eq!(made.replace("\r\n", "\n"), body, "section {name}");
        sections += 1;
        rest = after;
    }
    assert_eq!(sections, 10);
}

// ═══════════════════════════════════════════════════════════════
// The track geometry
// ═══════════════════════════════════════════════════════════════

#[test]
fn the_track_geometry() {
    let golden = testdata("geometry.golden");
    let mut geometry: Option<Ams2TrackGeometry> = None;
    let (mut cases, mut queries, mut matches) = (0, 0, 0);
    let mut lines = golden.lines().enumerate();
    while let Some((number, line)) = lines.next() {
        let p: Vec<&str> = line.split('\t').collect();
        match p[0] {
            "case" => {
                cases += 1;
                let aiw = base64_decode(p[2]).expect("base64");
                let gcl = base64_decode(p[3]).expect("base64");
                let (_, want) = lines.next().expect("the outcome");
                let parsed = Ams2TrackGeometry::parse(&aiw, &gcl, &format!("made-up:{}", p[1]));
                let made = match &parsed {
                    Err(message) => format!("error\t{message}"),
                    Ok(g) => format!(
                        "parsed\t{}{}\t{}\t{}",
                        bit(g.has_ai_corridor()),
                        bit(g.has_cut_mesh()),
                        g.source(),
                        g.anomalies().join(" | ")
                    ),
                };
                assert_eq!(made, want, "geometry case {} (line {})", p[1], number + 2);
                geometry = parsed.ok();
            }
            "q" => {
                queries += 1;
                let g = geometry.as_ref().expect("a geometry");
                let c: Vec<f32> = p[1].split(',').map(f32_of).collect();
                let made = match g.query(Vec3::new(c[0], c[1], c[2])) {
                    None => format!("q\t{}\tnone", p[1]),
                    Some(o) => format!(
                        "q\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}\t{}",
                        p[1],
                        opt_hex64(o.ai_left_m),
                        opt_hex64(o.ai_right_m),
                        opt_hex64(o.lateral_m),
                        opt_hex64(o.ai_distance_m),
                        o.flags
                            .map(|f| f.iter().map(|x| x.to_string()).collect::<Vec<_>>().join(","))
                            .unwrap_or_else(|| "-".to_string()),
                        o.triangle_matches
                            .map(|n| n.to_string())
                            .unwrap_or_else(|| "-".to_string()),
                        opt_hex64(o.minimum_height_delta_m),
                        opt_hex64(o.maximum_height_delta_m),
                        opt_hex64(o.ai_3d_distance_m),
                        opt_hex64(o.ai_xz_only_distance_m),
                        opt_hex64(o.ai_height_delta_m),
                        opt_hex64(o.ai_xz_only_height_delta_m),
                        opt_hex64(o.ai_second_3d_distance_m),
                        o.ai_projection_segment_differs.map(bit).unwrap_or("-")
                    ),
                };
                assert_eq!(made, line, "geometry.golden line {}", number + 1);
            }
            "match" => {
                matches += 1;
                let files: Vec<PathBuf> = p[1].split('|').map(PathBuf::from).collect();
                let found: Vec<String> = Ams2TrackGeometryService::match_archive_names(&files, p[2])
                    .iter()
                    .map(|f| f.to_string_lossy().into_owned())
                    .collect();
                assert_eq!(found.join("|"), p.get(3).copied().unwrap_or_default(), "match {}", p[2]);
            }
            other => panic!("geometry.golden: {other}"),
        }
    }
    assert!(cases == 19 && queries == 4 * 156 && matches == 7, "{cases} {queries} {matches}");
}

// ═══════════════════════════════════════════════════════════════
// The debug recording and the research recording
// ═══════════════════════════════════════════════════════════════

/// The three frames of the generator's `Recordings`: none, a full one, a bare one.
fn recording_frames() -> Vec<Option<TelemetryData>> {
    vec![
        None,
        Some(TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Race,
            race_state: RaceState::Racing,
            track_name: "N\u{fc}rburgring <GP>".to_string(),
            car_name: "Car \"A\" + B".to_string(),
            track_variation: "GP".to_string(),
            speed: 51.3,
            rpm: 7123.5,
            max_rpm: 8000.0,
            gear: 4,
            throttle: 0.123_456_79,
            brake: 1e-5,
            steering: -0.5,
            laps_completed: 3,
            current_lap: 4,
            lap_distance: 1234.5,
            current_lap_time: 42.125,
            last_lap_time: 91.3,
            best_lap_time: 90.05,
            position: 2,
            num_participants: 20,
            fuel_level: 0.5,
            fuel_capacity: 100.0,
            // (not 1e9: System.Text.Json writes that float as 1E+09, and pitcrew_core's JSON writer as 1000000000)
            tyre_temp: [80.0, 81.5, 79.25, 1.5e8],
            tyre_wear: [0.0, 0.1, 0.25, 1.0],
            version: 14,
            lap_invalidated: true,
            lap_validity_known: Some(true),
            tyres_out: 2,
            sequence_number: 77,
            track_length: 5148.0,
            world_position: [1.5, f32::NAN, -3.0],
            orientation: [0.1, 0.2, 0.3],
            previous_lap_valid: Some(false),
            track_limit_warnings: 2,
            penalty_reason: 5,
            track_limits: Some(Box::new(TrackLimitTelemetry {
                source: "test".to_string(),
                wheels_outside: Some(2),
                lap_valid: Some(false),
                path_lateral_m: Some(1.25),
                ..TrackLimitTelemetry::default()
            })),
            ..TelemetryData::default()
        }),
        Some(TelemetryData {
            game_state: GameState::IngamePaused,
            session_state: SessionState::Practice,
            track_name: "A".to_string(),
            car_name: "B".to_string(),
            tyres_out: -1,
            ..TelemetryData::default()
        }),
    ]
}

/// A line of JSON with the value of `"name": ...` (up to the comma or the end) replaced.
fn mask(line: &str, name: &str, with: &str) -> String {
    let key = format!("\"{name}\":");
    match line.find(&key) {
        Some(at) => {
            let start = at + key.len();
            let space = if line[start..].starts_with(' ') { " " } else { "" };
            let rest = &line[start + space.len()..];
            let end = if let Some(text) = rest.strip_prefix('"') {
                text.find('"').map(|e| e + 2).unwrap_or(rest.len())
            } else {
                rest.find([',', '}']).unwrap_or(rest.len())
            };
            format!("{}{space}{with}{}", &line[..start], &rest[end..])
        }
        None => line.to_string(),
    }
}

#[test]
fn the_debug_recording() {
    let dir = TempDir::new("debug");
    let statuses = Rc::new(RefCell::new(Vec::new()));
    let now = Rc::new(Cell::new(DateTime::utc_ymd_hms(2026, 12, 2, 10, 0, 0)));
    let mut debug = DebugRecorder::new(None, Rc::new(TestStrings::new()), dir.0.join("fallback"));
    let heard = statuses.clone();
    debug.on_status_message = Some(Box::new(move |m| heard.borrow_mut().push(m.to_string())));
    let clock = now.clone();
    debug.now = Box::new(move || clock.get());
    debug.record_event("early", "not recording yet");
    debug.start_recording(Some(&dir.0.join("debug"))).expect("a folder");
    for t in recording_frames() {
        debug.record_frame(
            t.as_ref(),
            AppDiagnostics {
                current_session_id: 5,
                local_record_count: 100,
                shared_memory_connected: true,
                db_initialized: true,
                db_path: Some("C:\\data\\telemetry.db".to_string()),
                db_size_bytes: 123_456_789_012,
                db_total_records: 7,
                last_coach_message: t.as_ref().map(|_| "Box, box".to_string()),
                ..AppDiagnostics::default()
            },
        );
        debug.record_frame(t.as_ref(), AppDiagnostics::default()); // too soon: left out
        debug.record_event("tts", "a line \u{2014} with a dash");
        now.set(now.get().add_seconds(0.52));
    }
    let file = debug.stop_recording().expect("a file");
    let name = file.file_name().expect("a name").to_string_lossy().into_owned();
    assert_eq!(name, "pitcrew_debug_2026-12-02_10-00-00.json");
    let json: Vec<String> = std::fs::read_to_string(&file)
        .expect("the recording")
        .replace("\r\n", "\n")
        .lines()
        .map(|line| mask(&mask(line, "WallClock", "\"<t>\""), "ElapsedSeconds", "0"))
        .map(|line| {
            if line.contains("\"DiagMessage\": \"PitCrew Debug Recording started") {
                "    \"DiagMessage\": \"<header>\"".to_string()
            } else {
                line
            }
        })
        .collect();
    let golden = testdata("debug.golden.json").replace("\r\n", "\n");
    let want: Vec<&str> = golden.lines().collect();
    for (i, (got, want)) in json.iter().zip(&want).enumerate() {
        assert_eq!(got, want, "debug.golden.json line {}", i + 1);
    }
    assert_eq!(json.len(), want.len());
    let statuses: Vec<String> = statuses.borrow().iter().map(|s| s.replace(&name, "<file>")).collect();
    assert_eq!(statuses.join("\n") + "\n", testdata("debug.status.txt").replace("\r\n", "\n"));
}

#[test]
fn the_research_recording() {
    let dir = TempDir::new("research");
    let mut recorder = TrackResearchRecorder::new(&dir.0.join("research")).expect("a file");
    let file = recorder.path().to_path_buf();
    for t in recording_frames() {
        let at = Some(DateTime::utc_now());
        recorder.record("Automobilista 2", t.as_ref(), at, t.as_ref().map(|_| "Ready"), t.is_none());
        recorder.record("Assetto <Corsa>", t.as_ref(), at, None, false);
    }
    recorder.dispose();
    let rows: Vec<String> = std::fs::read_to_string(&file)
        .expect("the recording")
        .replace("\r\n", "\n")
        .lines()
        .map(|line| {
            let line = mask(line, "utc", "\"<t>\"");
            let line = if line.contains("\"source_time\":null") {
                line
            } else {
                mask(&line, "source_time", "\"<t>\"")
            };
            mask(&line, "elapsed_seconds", "0")
        })
        .collect();
    let golden = testdata("research.golden.jsonl").replace("\r\n", "\n");
    let want: Vec<&str> = golden.lines().collect();
    for (i, (got, want)) in rows.iter().zip(&want).enumerate() {
        assert_eq!(got, want, "research.golden.jsonl line {}", i + 1);
    }
    assert_eq!(rows.len(), want.len());
    assert_eq!(rows.len(), 8, "the header, six frames, the footer");
}

// ═══════════════════════════════════════════════════════════════
// Without a golden file (the C# needs the server or the whole coaching engine): the rules by hand
// ═══════════════════════════════════════════════════════════════

fn driver(name: &str, position: i32) -> ParticipantData {
    ParticipantData {
        is_active: true,
        name: name.to_string(),
        race_position: position,
        ..ParticipantData::default()
    }
}

mod race_detection {
    use std::sync::Mutex;

    use super::*;
    use crate::api::{RaceDetectionResult, RaceUser};
    use crate::race::race_detection_service::RaceDetectionService;
    use crate::race::stand_ins::RacePresenceApi;

    #[derive(Default)]
    struct FakeServer {
        calls: Mutex<Vec<String>>,
    }

    impl RacePresenceApi for FakeServer {
        fn update_race_presence(
            &self,
            player: &str,
            track: &str,
            session: &str,
            names: &[&str],
            lobby: Option<&str>,
        ) -> Option<RaceDetectionResult> {
            let mut calls = self.calls.lock().unwrap();
            calls.push(format!("{player}|{track}|{session}|{}|{}", names.join(","), lobby.unwrap_or("-")));
            Some(RaceDetectionResult {
                pit_crew_users: vec![RaceUser { user_id: 7, ams_name: "B".to_string(), username: "bee".to_string() }],
                race_channel_id: Some(if calls.len() < 3 { 40 } else { 41 }),
            })
        }

        fn clear_race_presence(&self) {
            self.calls.lock().unwrap().push("clear".to_string());
        }
    }

    #[test]
    fn a_report_on_a_change_a_heartbeat_and_the_end() {
        let server = Arc::new(FakeServer::default());
        let heard = Rc::new(RefCell::new(Vec::new()));
        let time = Rc::new(Cell::new(1000.0));
        let mut service = RaceDetectionService::new();
        service.update_participants(Some(&TelemetryData::default())); // not initialized: nothing
        service.initialize(server.clone());
        service.run = Box::new(|work| work());
        let clock = time.clone();
        service.now = Box::new(move || clock.get());
        let (a, b, c) = (heard.clone(), heard.clone(), heard.clone());
        service.on_race_channel_available = Some(Box::new(move |id| a.borrow_mut().push(format!("channel {id}"))));
        service.on_pit_crew_users_detected =
            Some(Box::new(move |r| b.borrow_mut().push(format!("users {}", r.pit_crew_users.len()))));
        service.on_race_ended = Some(Box::new(move || c.borrow_mut().push("ended".to_string())));

        let mut t = TelemetryData {
            track_name: "Spa".to_string(),
            player_name: "A".to_string(),
            session_state: SessionState::Race,
            participants: vec![driver("A", 1), driver("B", 2), driver("  ", 3)],
            ..TelemetryData::default()
        };
        let tick = |service: &mut RaceDetectionService, t: &TelemetryData, seconds: f64| {
            time.set(time.get() + seconds);
            service.update_participants(Some(t));
        };
        tick(&mut service, &t, 0.0); // the first report
        tick(&mut service, &t, 4.0); // within five seconds: no check
        tick(&mut service, &t, 2.0); // nothing changed and no heartbeat due
        tick(&mut service, &t, 10.0); // the heartbeat, fifteen seconds after the report
        t.participants.push(driver("C", 3));
        tick(&mut service, &t, 5.0); // the field changed
        t.participants.truncate(1);
        tick(&mut service, &t, 1.0); // alone, no lobby: the race is over
        tick(&mut service, &t, 1.0);
        service.online_lobby = Some("lobby".to_string());
        tick(&mut service, &t, 9.0); // a server from race.ini is a session too
        service.dispose();

        assert_eq!(
            *server.calls.lock().unwrap(),
            [
                "A|Spa|Race|A,B|-",
                "A|Spa|Race|A,B|-",
                "A|Spa|Race|A,B,C|-",
                "clear",
                "A|Spa|Race||lobby",
                "clear"
            ]
        );
        assert_eq!(
            *heard.borrow(),
            ["channel 40", "users 1", "users 1", "channel 41", "users 1", "ended", "channel 41", "users 1"]
        );
        assert_eq!(service.active_race_channel_id(), Some(41));
        assert_eq!(service.detected_pit_crew_users().len(), 1);
    }
}

mod session_host {
    use super::*;
    use crate::race::session_host::{HostHooks, SessionHost};
    use crate::race::stand_ins::{
        AiChat, CornerAnalysis, CornerDetection, HostCoaching, LiveCoaching, TrackCorner, VoiceChat,
    };

    type Log = Rc<RefCell<Vec<String>>>;

    struct Window(Log);

    impl HostHooks for Window {
        fn frame_arrived(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("arrived".to_string());
        }
        fn show(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("show".to_string());
        }
        fn drift_mode(&mut self) -> bool {
            true
        }
        fn destruction_mode(&mut self) -> bool {
            false
        }
        fn rally_mode(&mut self) -> bool {
            false
        }
        fn before_session(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("before".to_string());
        }
        fn voices_on(&mut self) -> bool {
            true
        }
        fn other_car_frame(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("other car".to_string());
        }
        fn session_frame(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("session frame".to_string());
        }
        fn field_updated(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("field".to_string());
        }
        fn analysed(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("analysed".to_string());
        }
        fn after_session(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("after".to_string());
        }
        fn show_status(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("status".to_string());
        }
    }

    struct Coaches(Log);

    impl LiveCoaching for Coaches {
        fn carlo_strategy_context(&self) -> Option<String> {
            Some("one stop".to_string())
        }
        fn tyre_wear_per_lap(&self) -> Option<Vec<f32>> {
            None
        }
        fn fuel_per_lap(&self) -> f32 {
            0.02
        }
    }

    impl HostCoaching for Coaches {
        fn set_tts_enabled(&mut self, _on: bool) {}
        fn update_replay_viewing(&mut self, t: &TelemetryData, _game: &str) -> bool {
            t.game_state == GameState::IngameReplay
        }
        fn update_spotter(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("spotter".to_string());
        }
        fn watch_setup_screen(&mut self, _t: &TelemetryData, game: &str) {
            self.0.borrow_mut().push(format!("setup screen {game}"));
        }
        fn set_drift_mode(&mut self, on: bool) {
            self.0.borrow_mut().push(format!("drift {on}"));
        }
        fn set_destruction_mode(&mut self, _on: bool) {}
        fn set_rally_mode(&mut self, _on: bool) {}
        fn analyze_telemetry(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("analyse".to_string());
        }
    }

    struct Rest(Log);

    impl CornerDetection for Rest {
        fn process_telemetry(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("corners".to_string());
        }
        fn current_corners(&self) -> Option<Vec<TrackCorner>> {
            None
        }
        fn analysis(&self) -> Option<CornerAnalysis> {
            None
        }
    }

    impl VoiceChat for Rest {
        fn update_telemetry(&mut self, _t: &TelemetryData) {
            self.0.borrow_mut().push("voice".to_string());
        }
    }

    impl AiChat for Rest {
        fn is_configured(&self) -> bool {
            true
        }
    }

    struct NoHooks;

    impl RecorderHooks for NoHooks {
        fn log(&mut self, _action: &str, _detail: &str) {}
        fn session_starting(&mut self, _t: &TelemetryData) {}
        fn session_started(&mut self, _t: &TelemetryData, _session_id: i32) {}
        fn lap_saved(&mut self, _t: &TelemetryData, _stored_lap: i32, _valid: bool, _first: bool) {}
        fn lap_count_changed_unsaved(&mut self, _t: &TelemetryData) {}
        fn session_closing(&mut self) {}
        fn session_ending(&mut self, _session_id: i32) {}
        fn session_ended(&mut self, _session_id: i32, _records: i32) {}
        fn session_cleared(&mut self) {}
        fn telemetry_saved(&mut self, _records: i32) {}
        fn setup_saved(&mut self, _t: &TelemetryData) {}
    }

    #[test]
    fn a_frame_goes_through_the_app_in_the_order_of_the_csharp() {
        let dir = TempDir::new("host");
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(dir.0.to_str()));
        let log: Log = Rc::new(RefCell::new(Vec::new()));
        let time = Rc::new(Cell::new(5000.0));
        let mut recorder =
            SessionRecorder::new(store.clone(), Box::new(|| "Automobilista 2".to_string()), Box::new(NoHooks));
        let (utc, now) = (time.clone(), time.clone());
        recorder.utc_now = Box::new(move || utc.get());
        recorder.now = Box::new(move || now.get());
        let context = Rc::new(RefCell::new(HashMap::new()));
        let mut host = SessionHost::new(
            Box::new(Window(log.clone())),
            recorder,
            Rc::new(RefCell::new(Coaches(log.clone()))),
            Rc::new(ParticipantTracker::new()),
            Box::new(Rest(log.clone())),
            Box::new(Rest(log.clone())),
            RaceDataSummarizer::new(store, Rc::new(TestStrings::new())),
            Box::new(Rest(log.clone())),
            context.clone(),
        );
        let clock = time.clone();
        host.now = Box::new(move || clock.get());

        let mut t = TelemetryData {
            game_state: GameState::IngamePlaying,
            session_state: SessionState::Practice,
            track_name: "Spa".to_string(),
            car_name: "Car".to_string(),
            track_length: 7000.0,
            speed: 40.0,
            ..TelemetryData::default()
        };
        let drive = |host: &mut SessionHost<Coaches>, t: &mut TelemetryData| {
            time.set(time.get() + 0.05);
            t.sequence_number += 1;
            t.lap_distance += 2.0;
            t.world_position[0] += 2.0;
            host.tick(t);
        };
        drive(&mut host, &mut t);
        assert_eq!(
            *log.borrow(),
            [
                "arrived", "spotter", "show", "setup screen Automobilista 2", "drift true", "before",
                "session frame", "field", "analyse", "analysed", "after", "corners", "voice", "status"
            ]
        );
        assert!(host.recorder().session_id() > 0, "the session started");

        // a replay on screen: shown, held, nothing else
        log.borrow_mut().clear();
        t.game_state = GameState::IngameReplay;
        drive(&mut host, &mut t);
        assert_eq!(*log.borrow(), ["arrived", "show", "status"]);
        t.game_state = GameState::IngamePlaying;

        // after 600 frames the coaches' chat context is there, with Carlo's own numbers
        for _ in 0..600 {
            drive(&mut host, &mut t);
        }
        let context = context.borrow();
        assert_eq!(context.len(), 3);
        assert!(context["Carlo"].contains("one stop"), "{}", context["Carlo"]);
        assert!(host.recorder().record_count > 500, "frames were saved");
    }
}