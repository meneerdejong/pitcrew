//! Port of `Championship/AiLapLog.cs`.
//!
//! Time: the C# takes a `DateTime` per frame; here it is seconds as `f64` (the time of the frame, on a clock that only
//! runs forward; the records carry it back out). Inside, times are kept in .NET's ticks of 100 ns, so two frames a
//! whole second apart are exactly a second apart, as they are for a `DateTime`.

use super::ams2_verification::{self, PlanMatch};
use super::dotnet::{is_white, letters_and_digits_lower};
use super::driver_fields::{self, FieldKind};
use super::pass_calibration;
use super::server_ai_files::xml_files;
use super::xml_service;
use crate::models::{ParticipantData, PitMode, RaceState, SessionState, TelemetryData};
use std::collections::{BTreeMap, HashMap};
use std::path::Path;
use std::sync::Arc;
use std::time::UNIX_EPOCH;

/// The skills AMS2 reads for a driver, by XML name. Shared between the file entry and every record of that driver.
pub type Skills = Arc<BTreeMap<String, f32>>;

/// One driver in one custom AI file of the game folder, with the skills AMS2 reads for him (by XML name).
#[derive(Debug, Clone, PartialEq)]
pub struct AiFileEntry {
    /// The file's name without extension: the class.
    pub file: String,
    /// When the file was written (seconds since 1970, UTC).
    pub written_utc: f64,
    pub name: String,
    pub livery_name: String,
    pub skills: Skills,
}

/// One lap of one car, as [`AiLapLog`] saw it end. Skills are `None` for the player and for a car whose name is in no
/// custom AI file of its class.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct AiLapRecord {
    pub session_id: i32,
    /// The time of the frame the lap was recorded on.
    pub at_utc: f64,
    pub session_type: String,
    pub track: String,
    pub track_variation: String,
    pub driver_name: String,
    pub is_player: bool,
    pub car_class: String,
    pub car_name: String,
    /// The lap just completed: 1 is the first (from the grid in a race).
    pub lap: i32,
    pub lap_time: f32,
    /// The game marked the lap invalid at some point during it (a cut, a lap with a reset).
    pub invalid: bool,
    /// In the pit lane or garage at some point of the lap: an in- or out-lap.
    pub pit_lap: bool,
    /// The whole lap was watched (not joined halfway, no laps skipped): `traffic` covers all of it.
    pub seen_whole: bool,
    /// Share of the lap with another car less than [`TRAFFIC_SECONDS`] ahead on the track.
    pub traffic: f32,
    pub position: i32,
    pub rain_density: f32,
    pub ambient_temp: f32,
    pub track_temp: f32,
    /// The custom AI file (class file name) the skills come from, and when it was written.
    pub ai_file: Option<String>,
    pub ai_file_written_utc: Option<f64>,
    /// The name is in more than one file that fits the class: the newest was taken.
    pub ai_ambiguous: bool,
    pub skills: Option<Skills>,
}

/// One duel lap of a race: a lap the attacker started within [`pass_calibration::DUEL_GAP`] behind the defender, both
/// of a class and on the same lap, and how it ended at the line (`gap_after` below zero: he got by). The lap times are
/// from the line crossings; `pit` and `invalid` say either car was in the pit lane or had the lap marked. The skills
/// are the AI files' (aggression, defending, race skill ...), `None` for the player. What AMS2 does with aggression
/// and defending is learnt from these (pass_calibration, tools/champ-sim --ai-laps).
#[derive(Debug, Clone, PartialEq, Default)]
pub struct AiDuelRecord {
    pub session_id: i32,
    pub at_utc: f64,
    pub track: String,
    pub track_variation: String,
    pub car_class: String,
    /// The lap the duel was on (2 is the first possible: the start is no duel).
    pub lap: i32,
    pub attacker: String,
    pub defender: String,
    pub attacker_is_player: bool,
    pub defender_is_player: bool,
    pub gap_before: f64,
    pub gap_after: f64,
    pub attacker_lap_time: f64,
    pub defender_lap_time: f64,
    pub pit: bool,
    pub invalid: bool,
    pub attacker_file: Option<String>,
    pub defender_file: Option<String>,
    pub attacker_skills: Option<Skills>,
    pub defender_skills: Option<Skills>,
}

impl AiDuelRecord {
    pub fn passed(&self) -> bool {
        self.gap_after < 0.0
    }
}

/// A car less than this far ahead (in seconds at the follower's speed) makes the lap one in traffic.
pub const TRAFFIC_SECONDS: f32 = 1.0;

/// How long a completed lap may wait for the game to show its time (the counter can move first).
pub const LAP_TIME_WAIT: f64 = 2.0;

const TICKS_PER_SECOND: i64 = 10_000_000;

/// A time as a `DateTime` holds it: ticks of 100 ns (the whole seconds exactly, the fraction cut off at a tick).
fn to_ticks(seconds: f64) -> i64 {
    let whole = seconds.trunc();
    whole as i64 * TICKS_PER_SECOND + ((seconds - whole) * TICKS_PER_SECOND as f64) as i64
}

fn seconds(ticks: i64) -> f64 {
    ticks as f64 / TICKS_PER_SECOND as f64
}

#[derive(Debug, Clone, Default)]
struct Car {
    laps: i32,
    last_lap_time: f32,
    seen_whole: bool,
    invalid: bool,
    pit: bool,
    frames: i32,
    traffic_frames: i32,
    // A lap that ended while the game still showed the previous lap time
    pending_lap: i32,
    pending_since: i64,
    pending_invalid: bool,
    pending_pit: bool,
    pending_seen_whole: bool,
    pending_traffic: f32,
    pending_position: i32,
}

#[derive(Debug, Clone)]
struct Crossing {
    name: String,
    class: String,
    at: i64,
    position: i32,
}

#[derive(Debug, Clone)]
struct OpenDuel {
    attacker: String,
    defender: String,
    class: String,
    lap: i32,
    gap_before: f64,
    attacker_start: i64,
    defender_start: i64,
    deadline: i64,
    attacker_end: Option<i64>,
    defender_end: Option<i64>,
    attacker_end_position: i32,
    defender_end_position: i32,
    pit: bool,
    invalid: bool,
}

/// The laps of the AI cars next to the skills AMS2 gave them (22 October 2026, the first step towards an offline
/// championship where every player races the others as AI). What lap time a race_skill of 0.62 gives is not known: it
/// differs per class and track, and AMS2's own opponent slider, which shared memory does not show, moves it too.
/// Every AMS2 race already holds the answer: the custom AI file says what each AI was given, and the participant list
/// says what lap time came of it. Compared within one session, the slider, the track, the car and the weather are the
/// same for all.
///
/// The skills are read from the files in the game folder when the session starts, not from the championship in
/// memory: that is what AMS2 loaded, whoever wrote it (a championship, the PitCrew server's list, the player's own
/// file). The player's own laps go along without skills, for comparing a human with the AI in the same race later.
#[derive(Debug, Default)]
pub struct AiLapLog {
    cars: HashMap<String, Car>,
    by_name: HashMap<String, Vec<AiFileEntry>>,
    session_id: i32,

    /// Duels: who crossed the line when, per lap completed; the duel laps under way; the ones that ended.
    line: HashMap<i32, Vec<Crossing>>,
    open: Vec<OpenDuel>,
    duels: Vec<AiDuelRecord>,
}

impl AiLapLog {
    pub fn new() -> Self {
        Self::default()
    }

    /// The duel laps that ended since the last call (races only).
    pub fn take_duels(&mut self) -> Vec<AiDuelRecord> {
        std::mem::take(&mut self.duels)
    }

    /// How many names of the AI files the session knows (for the log).
    pub fn known_drivers(&self) -> usize {
        self.by_name.len()
    }

    pub fn name_key(name: &str) -> String {
        letters_and_digits_lower(name)
    }

    /// Every driver of every custom AI file in `dir`. A file that does not read is skipped.
    pub fn read_files(dir: Option<&Path>) -> Vec<AiFileEntry> {
        let mut entries = Vec::new();
        let Some(dir) = dir.filter(|d| !d.as_os_str().is_empty() && d.is_dir()) else {
            return entries;
        };
        for path in xml_files(dir).unwrap_or_default() {
            let Ok(drivers) = xml_service::import(&path) else {
                continue;
            };
            let file = path.file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_default();
            let written = std::fs::metadata(&path)
                .and_then(|m| m.modified())
                .ok()
                .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
                .map_or(0.0, |d| d.as_secs_f64());
            for d in &drivers {
                let skills: BTreeMap<String, f32> = driver_fields::game_xml()
                    .iter()
                    .filter(|f| f.kind == FieldKind::Decimal)
                    .map(|f| (f.xml.expect("a game field has a tag").to_string(), f.get_float(d)))
                    .collect();
                entries.push(AiFileEntry {
                    file: file.clone(),
                    written_utc: written,
                    name: d.name().to_string(),
                    livery_name: d.livery_name().to_string(),
                    skills: Arc::new(skills),
                });
            }
        }
        entries
    }

    /// A new session: forget the cars, and take the AI files as they are now.
    pub fn start_session(&mut self, session_id: i32, files: &[AiFileEntry]) {
        self.session_id = session_id;
        self.cars.clear();
        self.clear_duels();
        self.by_name = HashMap::new();
        for entry in files {
            let key = Self::name_key(&entry.name);
            if !key.is_empty() {
                self.by_name.entry(key).or_default().push(entry.clone());
            }
        }
    }

    /// A frame of the game, with its time in seconds. Returns the laps that ended (usually none). Only frames of a
    /// running session: no replays, no frozen frames (the caller checks).
    pub fn frame(&mut self, t: &TelemetryData, now_utc: f64) -> Vec<AiLapRecord> {
        let now = to_ticks(now_utc);
        let mut done = Vec::new();
        let cars: Vec<&ParticipantData> = t.participants.iter().filter(|p| p.is_active && !is_white(&p.name)).collect();
        if cars.is_empty() {
            return done;
        }

        let in_traffic = in_traffic(&cars, t.track_length);
        for (i, p) in cars.iter().enumerate() {
            let pit = p.pit_mode != PitMode::None;
            let mut c = match self.cars.remove(&p.name) {
                Some(c) if p.laps_completed >= c.laps => c,
                known => {
                    // A restart: the line of the race before means nothing now
                    if known.is_some() {
                        self.clear_duels();
                    }
                    // First seen, or a restart (the counter went back). Seen from the grid the first lap is watched
                    // whole; joined halfway through a lap its time is still the game's, but what happened in it was
                    // not seen.
                    self.cars.insert(
                        p.name.clone(),
                        Car {
                            laps: p.laps_completed,
                            last_lap_time: p.last_lap_time,
                            pit,
                            seen_whole: p.laps_completed == 0 && p.race_state == RaceState::NotStarted,
                            ..Default::default()
                        },
                    );
                    continue;
                }
            };

            if c.pending_lap > 0 {
                // The time of the lap shows up as a change of the last lap time. Still the old one after two seconds:
                // no time for this lap (AMS2 shows none for some laps), and the old one is not this lap's.
                if p.last_lap_time > 0.0 && (p.last_lap_time - c.last_lap_time).abs() > 0.0005 {
                    done.push(self.record(t, p, &c, now));
                    c.pending_lap = 0;
                } else if seconds(now - c.pending_since) >= LAP_TIME_WAIT {
                    c.pending_lap = 0;
                }
            }

            if p.laps_completed > c.laps {
                let continuous = p.laps_completed == c.laps + 1;
                self.crossed(t, p, continuous, c.pit, c.invalid, c.last_lap_time, now);
                // A lap still waiting for its time when the next one ends is dropped: which time is whose is not sure
                c.pending_lap = p.laps_completed;
                c.pending_since = now;
                c.pending_invalid = c.invalid;
                c.pending_pit = c.pit;
                c.pending_seen_whole = c.seen_whole && p.laps_completed == c.laps + 1;
                c.pending_traffic = if c.frames > 0 { c.traffic_frames as f32 / c.frames as f32 } else { 0.0 };
                c.pending_position = p.race_position;
                c.laps = p.laps_completed;
                c.invalid = false;
                c.pit = pit; // leaving the pits starts an out-lap
                c.frames = 0;
                c.traffic_frames = 0;
                c.seen_whole = true;

                let shown_already = p.last_lap_time > 0.0 && (p.last_lap_time - c.last_lap_time).abs() > 0.0005;
                if shown_already {
                    done.push(self.record(t, p, &c, now));
                    c.pending_lap = 0;
                }
            }

            c.last_lap_time = p.last_lap_time;
            c.invalid |= p.lap_invalidated;
            c.pit |= pit;
            c.frames += 1;
            if in_traffic[i] {
                c.traffic_frames += 1;
            }
            self.cars.insert(p.name.clone(), c);
        }
        done
    }

    fn record(&self, t: &TelemetryData, p: &ParticipantData, c: &Car, now: i64) -> AiLapRecord {
        let is_player = if !t.player_name.is_empty() { p.name == t.player_name } else { p.race_position == t.position };
        let (entry, ambiguous) = if is_player { (None, false) } else { self.lookup(&p.name, Some(&p.car_class)) };
        AiLapRecord {
            session_id: self.session_id,
            at_utc: seconds(now),
            session_type: format!("{:?}", t.session_state),
            track: t.track_name.clone(),
            track_variation: t.track_variation.clone(),
            driver_name: p.name.clone(),
            is_player,
            car_class: p.car_class.clone(),
            car_name: p.car_name.clone(),
            lap: c.pending_lap,
            lap_time: p.last_lap_time,
            invalid: c.pending_invalid,
            pit_lap: c.pending_pit,
            seen_whole: c.pending_seen_whole,
            traffic: c.pending_traffic,
            position: c.pending_position,
            rain_density: t.rain_density,
            ambient_temp: t.ambient_temp,
            track_temp: t.track_temp,
            ai_file: entry.map(|e| e.file.clone()),
            ai_file_written_utc: entry.map(|e| e.written_utc),
            ai_ambiguous: entry.is_some() && ambiguous,
            skills: entry.map(|e| e.skills.clone()),
        }
    }

    fn clear_duels(&mut self) {
        self.line.clear();
        self.open.clear();
    }

    /// A car crossed the line (in a race). It ends the duel laps it was in; and a car of its class that crossed for
    /// this lap within [`pass_calibration::DUEL_GAP`] before it makes the next lap a duel. Only a car that crossed
    /// every line counts as the one ahead: the list holds only crossings seen as they happened.
    ///
    /// `last_lap_time`: the car's last lap time as the frame before showed it.
    #[allow(clippy::too_many_arguments)]
    fn crossed(&mut self, t: &TelemetryData, p: &ParticipantData, continuous: bool, pit_lap: bool, invalid_lap: bool, last_lap_time: f32, at: i64) {
        if t.session_state != SessionState::Race {
            return;
        }
        let cls = p.car_class.as_str();
        let lap = p.laps_completed;

        let mut i = 0;
        while i < self.open.len() {
            let d = &mut self.open[i];
            if d.lap != lap || (d.attacker != p.name && d.defender != p.name) {
                i += 1;
                continue;
            }
            if d.attacker == p.name {
                d.attacker_end = Some(at);
                d.attacker_end_position = p.race_position;
            } else {
                d.defender_end = Some(at);
                d.defender_end_position = p.race_position;
            }
            d.pit |= pit_lap;
            d.invalid |= invalid_lap;
            if let (Some(attacker_end), Some(defender_end)) = (d.attacker_end, d.defender_end) {
                let d = self.open.remove(i);
                let finished = self.finish(t, &d, attacker_end, defender_end);
                self.duels.push(finished);
            } else {
                i += 1;
            }
        }
        // One of them pitted for long, retired or left the list: no outcome
        self.open.retain(|d| at <= d.deadline);

        let crossed = self.line.entry(lap).or_default();
        if continuous {
            // Crossed in the same frame: the game's order says who was ahead
            let mut ahead: Option<&Crossing> = None;
            for x in crossed.iter().filter(|x| x.class == cls && x.name != p.name && (x.at < at || x.position < p.race_position)) {
                if ahead.is_none_or(|a| (x.at, x.position) > (a.at, a.position)) {
                    ahead = Some(x);
                }
            }
            if let Some(ahead) = ahead.filter(|a| seconds(at - a.at) <= pass_calibration::DUEL_GAP) {
                let last_lap: f64 = if last_lap_time > 0.0 { last_lap_time as f64 } else { 300.0 };
                self.open.push(OpenDuel {
                    attacker: p.name.clone(),
                    defender: ahead.name.clone(),
                    class: cls.to_string(),
                    lap: lap + 1,
                    gap_before: seconds(at - ahead.at),
                    attacker_start: at,
                    defender_start: ahead.at,
                    deadline: at + to_ticks((2.0 * last_lap).max(120.0)),
                    attacker_end: None,
                    defender_end: None,
                    attacker_end_position: 0,
                    defender_end_position: 0,
                    pit: false,
                    invalid: false,
                });
            }
        }
        crossed.push(Crossing { name: p.name.clone(), class: cls.to_string(), at, position: p.race_position });
    }

    fn finish(&self, t: &TelemetryData, d: &OpenDuel, attacker_end: i64, defender_end: i64) -> AiDuelRecord {
        let is_player = |name: &str| {
            if !t.player_name.is_empty() {
                name == t.player_name
            } else {
                t.participants.iter().any(|q| q.name == name && q.race_position == t.position)
            }
        };
        let attacker_is_player = is_player(&d.attacker);
        let defender_is_player = is_player(&d.defender);
        let attacker = if attacker_is_player { None } else { self.lookup(&d.attacker, Some(&d.class)).0 };
        let defender = if defender_is_player { None } else { self.lookup(&d.defender, Some(&d.class)).0 };
        AiDuelRecord {
            session_id: self.session_id,
            at_utc: seconds(attacker_end.max(defender_end)),
            track: t.track_name.clone(),
            track_variation: t.track_variation.clone(),
            car_class: d.class.clone(),
            lap: d.lap,
            attacker: d.attacker.clone(),
            defender: d.defender.clone(),
            attacker_is_player,
            defender_is_player,
            gap_before: d.gap_before,
            gap_after: if attacker_end != defender_end {
                seconds(attacker_end - defender_end)
            } else if d.attacker_end_position < d.defender_end_position {
                -0.001 // the same frame: by the game's order
            } else {
                0.001
            },
            attacker_lap_time: seconds(attacker_end - d.attacker_start),
            defender_lap_time: seconds(defender_end - d.defender_start),
            pit: d.pit,
            invalid: d.invalid,
            attacker_file: attacker.map(|e| e.file.clone()),
            defender_file: defender.map(|e| e.file.clone()),
            attacker_skills: attacker.map(|e| e.skills.clone()),
            defender_skills: defender.map(|e| e.skills.clone()),
        }
    }

    /// The file entry for this name in this class, and whether the name was in more than one file that fits. AMS2
    /// reads the file of the class being raced, so a name that is only in another class's file has no skills here.
    /// Without a class name from the game, a single entry is taken.
    pub fn lookup(&self, name: &str, car_class: Option<&str>) -> (Option<&AiFileEntry>, bool) {
        let Some(entries) = self.by_name.get(&Self::name_key(name)).filter(|e| !e.is_empty()) else {
            return (None, false);
        };
        // The newest; of two written at the same moment the first
        fn newest<'a>(entries: impl Iterator<Item = &'a AiFileEntry>) -> Option<&'a AiFileEntry> {
            entries.fold(None, |best: Option<&AiFileEntry>, e| match best {
                Some(b) if e.written_utc <= b.written_utc => Some(b),
                _ => Some(e),
            })
        }
        let Some(class) = car_class.filter(|c| !is_white(c)) else {
            return (newest(entries.iter()), entries.len() > 1);
        };
        let fitting: Vec<&AiFileEntry> = entries.iter().filter(|e| ams2_verification::match_class(&e.file, Some(class)) == PlanMatch::Match).collect();
        if fitting.is_empty() {
            return (None, false);
        }
        (newest(fitting.iter().copied()), fitting.len() > 1)
    }
}

/// For every car: is another car less than [`TRAFFIC_SECONDS`] ahead of it on the track?
fn in_traffic(cars: &[&ParticipantData], track_length: f32) -> Vec<bool> {
    let mut result = vec![false; cars.len()];
    if track_length < 100.0 {
        return result;
    }
    for i in 0..cars.len() {
        let a = cars[i];
        if a.pit_mode != PitMode::None || a.current_lap_distance < 0.0 {
            continue;
        }
        let reach = a.speed.max(10.0) * TRAFFIC_SECONDS;
        for (j, b) in cars.iter().enumerate() {
            if result[i] {
                break;
            }
            if i == j {
                continue;
            }
            if b.pit_mode != PitMode::None || b.current_lap_distance < 0.0 {
                continue;
            }
            let mut ahead = (b.current_lap_distance - a.current_lap_distance) % track_length;
            if ahead < 0.0 {
                ahead += track_length;
            }
            if ahead > 0.5 && ahead < reach {
                result[i] = true;
            }
        }
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::championship_engine::sim::*;
    use crate::championship::dotnet::DotNetRandom;
    use crate::championship::livery_database::get_liveries;
    use crate::championship::{vehicle_classes, Driver};
    use crate::models::GameState;

    const PLAYER: &str = "Sim Player";
    const DT: f64 = 0.1;
    const LENGTH: f32 = 4000.0;
    const LAPS: i32 = 8;
    const PERCENT_PER_TENTH: f64 = -1.0;
    const PLAYER_SKILL: f64 = 0.55;

    struct TrueLap {
        name: String,
        lap: i32,
        time: f32,
        invalid: bool,
        pit: bool,
        dropped: bool,
    }

    #[derive(Default)]
    struct FakeCar {
        name: String,
        index: usize,
        skill: f64,
        dist: f64,
        lap_start: f64,
        lap_time: f64,
        laps: i32,
        shown: f32,
        show_next: Option<f32>,
        invalid: bool,
        pit: bool,
        pit_now: bool,
    }

    /// tools/champ-sim's FakeRace: a race as AMS2's shared memory shows it, made up: the AI of a field spread around a
    /// 4 km lap, each with a lap time that follows its race skill (-1 % per 0.1, plus a tenth of noise), a car from
    /// another class's file, and the player. Made to trip the logger: the odd cars show their lap time a frame after
    /// the lap counter moves, car 3 never shows its third lap's time, car 4 goes through the pits at the end of lap 3,
    /// car 6 cuts on lap 2.
    struct FakeRace {
        truth: Vec<TrueLap>,
        /// When each car crossed the line completing each lap (s since the start).
        crossings: HashMap<(String, i32), f64>,
        cars: Vec<FakeCar>,
        class: String,
        now: f64,
        ticks: i32,
    }

    impl FakeRace {
        fn new(field: &[Driver], other_class_driver: &str, class_name: &str, rng: &mut DotNetRandom, spread: f64) -> Self {
            let mut entrants: Vec<(String, f64)> = field.iter().map(|d| (d.name().to_string(), d.race_skill() as f64)).collect();
            entrants.push((other_class_driver.to_string(), 0.5));
            entrants.push((PLAYER.to_string(), PLAYER_SKILL));
            let count = entrants.len();
            let cars = entrants
                .into_iter()
                .enumerate()
                .map(|(i, (name, skill))| FakeCar {
                    name,
                    index: i,
                    skill,
                    dist: i as f64 * LENGTH as f64 * spread / count as f64,
                    lap_time: Self::lap_time_for(skill, rng),
                    ..Default::default()
                })
                .collect();
            Self { truth: Vec::new(), crossings: HashMap::new(), cars, class: class_name.to_string(), now: 0.0, ticks: 0 }
        }

        fn lap_time_for(skill: f64, rng: &mut DotNetRandom) -> f64 {
            100.0 * (1.0 + PERCENT_PER_TENTH / 100.0 * (skill - 0.5) * 10.0) + (rng.next_double() - 0.5) * 0.2
        }

        fn done(&self) -> bool {
            self.cars.iter().all(|c| c.laps >= LAPS)
        }

        fn step(&mut self, rng: &mut DotNetRandom) -> TelemetryData {
            let length = LENGTH as f64;
            self.ticks += 1;
            self.now += DT;
            for c in &mut self.cars {
                if let Some(shown) = c.show_next.take() {
                    c.shown = shown;
                }
                if c.laps >= LAPS {
                    c.pit_now = false; // finished: parked
                    continue;
                }
                c.pit_now = c.index == 4 && c.laps == 2 && c.dist > length * 0.8;
                c.pit |= c.pit_now;
                if c.index == 6 && c.laps == 1 && c.dist > length / 2.0 {
                    c.invalid = true;
                }
                let speed = length / c.lap_time;
                let before = c.dist;
                c.dist += speed * DT;
                if c.dist < length {
                    continue;
                }

                // The moment it crossed the line, between two frames: lap times in milliseconds, as the game has them
                let crossed = self.now - DT + (length - before) / speed;
                c.dist -= length;
                let time = (((crossed - c.lap_start) * 1000.0).round_ties_even() / 1000.0) as f32;
                c.laps += 1;
                let lap = c.laps;
                // Car 3 never shows its third lap's time; and a lap as fast as the one before to the millisecond shows
                // no change, so the log cannot tell it from the old time either
                let dropped = (c.index == 3 && lap == 3) || (time - c.show_next.unwrap_or(c.shown)).abs() < 0.0005;
                self.truth.push(TrueLap { name: c.name.clone(), lap, time, invalid: c.invalid, pit: c.pit, dropped });
                self.crossings.insert((c.name.clone(), lap), crossed);
                if !dropped {
                    if c.index % 2 == 1 {
                        c.show_next = Some(time);
                    } else {
                        c.shown = time;
                    }
                }
                c.lap_start = crossed;
                c.invalid = false;
                c.pit = c.pit_now; // crossing the line in the pit lane: the next lap is an out-lap
                c.lap_time = Self::lap_time_for(c.skill, rng);
            }

            let mut order: Vec<&FakeCar> = self.cars.iter().collect();
            order.sort_by(|a, b| b.laps.cmp(&a.laps).then(b.dist.total_cmp(&a.dist)));
            let ticks = self.ticks;
            let participants: Vec<ParticipantData> = order
                .iter()
                .enumerate()
                .map(|(i, c)| ParticipantData {
                    is_active: true,
                    name: c.name.clone(),
                    car_class: self.class.clone(),
                    car_name: "Sim car".to_string(),
                    current_lap_distance: c.dist as f32,
                    speed: if c.laps >= LAPS { 0.0 } else { (length / c.lap_time) as f32 },
                    laps_completed: c.laps,
                    last_lap_time: c.shown,
                    pit_mode: if c.pit_now { PitMode::InPit } else { PitMode::None },
                    lap_invalidated: c.invalid,
                    race_position: i as i32 + 1,
                    race_state: if ticks == 1 {
                        RaceState::NotStarted
                    } else if c.laps >= LAPS {
                        RaceState::Finished
                    } else {
                        RaceState::Racing
                    },
                    ..Default::default()
                })
                .collect();
            TelemetryData {
                game_state: GameState::IngamePlaying,
                session_state: SessionState::Race,
                track_name: "Sim Ring".to_string(),
                track_variation: "GP".to_string(),
                track_length: LENGTH,
                player_name: PLAYER.to_string(),
                position: participants.iter().find(|p| p.name == PLAYER).unwrap().race_position,
                participants,
                ..Default::default()
            }
        }
    }

    struct Ran {
        race: FakeRace,
        records: Vec<AiLapRecord>,
        duels: Vec<AiDuelRecord>,
        ticks: i32,
    }

    fn run(field: &[Driver], files: &[AiFileEntry], rng: &mut DotNetRandom, spread: f64) -> Ran {
        let mut log = AiLapLog::new();
        log.start_session(77, files);
        let class = vehicle_classes::find_by_file_name(GT3).unwrap().display_name;
        let mut race = FakeRace::new(field, "Only In Gt Four", class, rng, spread);
        let (mut records, mut duels) = (Vec::new(), Vec::new());
        // The game goes on sending frames after the finish (the last lap time may show a frame late)
        let (mut ticks, mut after) = (0, 0);
        while after < 30 && ticks < 20_000 {
            if race.done() {
                after += 1;
            }
            let frame = race.step(rng);
            records.extend(log.frame(&frame, ticks as f64 * DT));
            duels.extend(log.take_duels());
            ticks += 1;
        }
        Ran { race, records, duels, ticks }
    }

    /// The game folder of tools/champ-sim's check: the championship's file, another class's file with one of the same
    /// names, and a broken one. With dice `new Random(6)`, as the C# reference run.
    fn setup(rng: &mut DotNetRandom, dir: &Path) -> (Vec<Driver>, Vec<AiFileEntry>) {
        let engine = new_season(GT3, 20, 5, 4, rng);
        let (field, _) = engine.build_game_field_with(5, get_liveries(GT3), rng);
        let _ = std::fs::remove_dir_all(dir);
        std::fs::create_dir_all(dir).unwrap();
        xml_service::export(&field, &dir.join(format!("{GT3}.xml"))).unwrap();
        let mut other = Driver::new();
        other.set_name(field[0].name());
        other.set_livery_name("x");
        other.set_race_skill(0.123);
        let mut gt4_only = Driver::new();
        gt4_only.set_name("Only In Gt Four");
        gt4_only.set_livery_name("y");
        gt4_only.set_race_skill(0.5);
        xml_service::export(&[other, gt4_only], &dir.join("GT4.xml")).unwrap();
        std::fs::write(dir.join("broken.xml"), "<custom_ai_drivers><driver>").unwrap();
        let files = AiLapLog::read_files(Some(dir));
        (field, files)
    }

    fn near(a: f64, b: f64) -> bool {
        (a - b).abs() < 1e-6 * b.abs().max(1.0)
    }

    // The made-up races of tools/champ-sim through the log; the counts and sums are the C# log's on the same races
    // (.NET 10, `new Random(6)`).
    #[test]
    fn the_made_up_races_are_logged_as_the_csharp_logs_them() {
        let dir = std::env::temp_dir().join(format!("pitcrew_rust_ailaps_{}", std::process::id()));
        let mut rng = DotNetRandom::new(6);
        let (field, files) = setup(&mut rng, &dir);
        std::fs::remove_dir_all(&dir).unwrap();
        assert_eq!(files.len(), field.len() + 2, "the AI files read (a broken file is skipped)");

        // ── The field spread over the whole lap ──
        let first = run(&field, &files, &mut rng, 1.0);
        let (race, records, duels) = (&first.race, &first.records, &first.duels);
        assert_eq!((first.ticks, records.len(), race.truth.len(), race.truth.iter().filter(|t| t.dropped).count()), (8066, 175, 176, 1));
        let sum = |r: &[AiLapRecord], f: fn(&AiLapRecord) -> f64| r.iter().map(f).sum::<f64>();
        assert!(near(sum(records, |r| r.lap_time as f64), 16503.35994386673));
        assert!(near(sum(records, |r| r.traffic as f64), 11.85906692687422));
        let count = |r: &[AiLapRecord], f: fn(&AiLapRecord) -> bool| r.iter().filter(|x| f(x)).count();
        assert_eq!((count(records, |r| r.invalid), count(records, |r| r.pit_lap), count(records, |r| r.seen_whole)), (1, 2, 175));
        assert_eq!((count(records, |r| r.skills.is_some()), count(records, |r| r.is_player)), (159, 8));
        assert_eq!((duels.len(), duels.iter().filter(|d| d.passed()).count()), (9, 4));
        assert!(near(duels.iter().map(|d| d.gap_before).sum(), 4.5) && near(duels.iter().map(|d| d.gap_after).sum(), 0.701));
        assert_eq!((duels.iter().filter(|d| d.pit).count(), duels.iter().filter(|d| d.invalid).count()), (0, 0));
        assert!(duels.iter().all(|d| d.attacker_skills.is_some()));
        assert_eq!((duels[0].attacker.as_str(), duels[0].defender.as_str(), duels[0].lap), ("Oliver Hartley", "Callum Price", 5));

        // tools/champ-sim's checks on this race
        let got: HashMap<(&str, i32), &AiLapRecord> = records.iter().map(|r| ((r.driver_name.as_str(), r.lap), r)).collect();
        assert_eq!(got.len(), records.len(), "every lap that ended is logged once");
        for t in &race.truth {
            match got.get(&(t.name.as_str(), t.lap)) {
                Some(r) => {
                    assert!(!t.dropped, "a lap whose time the game never shows is left out");
                    assert!((r.lap_time - t.time).abs() <= 0.001, "{} L{}: its own time, also shown a frame late", t.name, t.lap);
                    assert_eq!((r.invalid, r.pit_lap), (t.invalid, t.pit), "{} L{}", t.name, t.lap);
                }
                None => assert!(t.dropped, "{} L{} is missing", t.name, t.lap),
            }
        }
        assert!(race.truth.iter().any(|t| t.invalid) && race.truth.iter().filter(|t| t.pit).count() == 2);
        let by_name: HashMap<&str, &Driver> = field.iter().map(|d| (d.name(), d)).collect();
        for r in records.iter() {
            assert!((0.0..=1.0).contains(&r.traffic) && r.session_id == 77 && r.session_type == "Race");
            assert!((r.track.as_str(), r.track_variation.as_str(), r.car_name.as_str()) == ("Sim Ring", "GP", "Sim car"));
            if let Some(driver) = by_name.get(r.driver_name.as_str()) {
                // The skills are the ones in the file of the class being raced, not another class's with the same name
                let skills = r.skills.as_ref().expect("an AI of the field has skills");
                assert!((skills["race_skill"] - driver.race_skill()).abs() < 0.0001);
                assert!(r.ai_file.as_deref() == Some(GT3) && !r.ai_ambiguous && r.ai_file_written_utc.is_some() && !r.is_player);
            } else {
                // No skills for a name only in another class's file, nor for the player
                assert!(r.skills.is_none() && r.ai_file.is_none() && r.is_player == (r.driver_name == PLAYER));
            }
            if r.lap == 1 {
                assert!(r.seen_whole, "the first lap from the grid counts as watched whole");
            }
        }

        // ── The field bunched into a third of the lap: duels enough ──
        let second = run(&field, &files, &mut rng, 0.33);
        let (race, records, duels) = (&second.race, &second.records, &second.duels);
        assert_eq!((second.ticks, records.len(), race.truth.len(), race.truth.iter().filter(|t| t.dropped).count()), (8093, 174, 176, 2));
        assert!(near(sum(records, |r| r.lap_time as f64), 17106.875));
        assert!(near(sum(records, |r| r.traffic as f64), 46.319924221839756));
        assert_eq!((count(records, |r| r.invalid), count(records, |r| r.pit_lap), count(records, |r| r.seen_whole)), (1, 2, 174));
        assert_eq!((count(records, |r| r.skills.is_some()), count(records, |r| r.is_player)), (158, 8));
        assert_eq!((duels.len(), duels.iter().filter(|d| d.passed()).count()), (44, 12));
        assert!(near(duels.iter().map(|d| d.gap_before).sum(), 22.3) && near(duels.iter().map(|d| d.gap_after).sum(), 21.099));
        assert_eq!((duels.iter().filter(|d| d.pit).count(), duels.iter().filter(|d| d.invalid).count()), (2, 0));
        assert_eq!((duels[0].attacker.as_str(), duels[0].defender.as_str(), duels[0].lap), ("Charlie Webb", "Adam Pryce", 2));
        // The dice thrown as often as the C# threw them
        assert_eq!(rng.next(), 1800926570);

        // The duels as they really were, from the exact crossings: a lap started within the duel gap behind the car
        // that crossed just before for the same lap, and who was ahead at the end of it
        let mut sure = 0;
        for ((name, lap), at) in &race.crossings {
            let ahead = race.crossings.iter().filter(|((n, l), a)| l == lap && n != name && *a < at).max_by(|x, y| x.1.total_cmp(y.1));
            let Some(((ahead_name, _), ahead_at)) = ahead else {
                continue;
            };
            let gap = at - ahead_at;
            let (Some(a2), Some(d2)) = (race.crossings.get(&(name.clone(), lap + 1)), race.crossings.get(&(ahead_name.clone(), lap + 1))) else {
                continue;
            };
            // Frames are a tenth apart: a gap within a frame of the limit (or of zero) may fall either way
            if !(0.15..=0.85).contains(&gap) {
                continue;
            }
            sure += 1;
            let logged = duels.iter().find(|d| d.attacker == *name && d.defender == *ahead_name && d.lap == lap + 1);
            let logged = logged.unwrap_or_else(|| panic!("{name} on {ahead_name} lap {} gap {gap:.2} is not logged", lap + 1));
            assert_eq!(logged.passed(), a2 < d2, "{name} on {ahead_name} lap {}", lap + 1);
            assert!((logged.attacker_lap_time - (a2 - at)).abs() <= 0.15 && (logged.defender_lap_time - (d2 - ahead_at)).abs() <= 0.15);
        }
        assert!(sure >= 10, "{sure} duel laps started 0.15-0.85 s behind");
        for d in duels.iter() {
            assert!(d.lap >= 2, "none on the first lap");
            if d.gap_before >= 0.15 {
                let true_gap = race.crossings[&(d.attacker.clone(), d.lap - 1)] - race.crossings[&(d.defender.clone(), d.lap - 1)];
                assert!(true_gap > 0.0 && true_gap <= 1.15, "no duel that was not one: {} on {}", d.attacker, d.defender);
            }
            // With the aggression and defending of both AI files, and the player marked as himself without skills
            for (name, is_player, skills, file, skill) in [
                (&d.attacker, d.attacker_is_player, &d.attacker_skills, &d.attacker_file, "aggression"),
                (&d.defender, d.defender_is_player, &d.defender_skills, &d.defender_file, "defending"),
            ] {
                assert_eq!(is_player, name == PLAYER);
                match by_name.get(name.as_str()) {
                    Some(driver) => {
                        let value = if skill == "aggression" { driver.aggression() } else { driver.defending() };
                        assert!((skills.as_ref().unwrap()[skill] - value).abs() < 0.0001 && file.as_deref() == Some(GT3));
                    }
                    None => assert!(skills.is_none() && file.is_none()),
                }
            }
        }
    }

    fn entry(file: &str, written: f64, name: &str) -> AiFileEntry {
        AiFileEntry { file: file.into(), written_utc: written, name: name.into(), livery_name: "L".into(), skills: Arc::new(BTreeMap::from([("race_skill".to_string(), written as f32)])) }
    }

    #[test]
    fn lookup_takes_the_file_of_the_class_and_the_newest_of_several() {
        let mut log = AiLapLog::new();
        log.start_session(1, &[
            entry("GT3", 10.0, "Jan Jansen"),
            entry("GT4", 30.0, "Jan Jansen"),
            entry("GT3", 20.0, "JAN  jansen"), // the same name after matching: a second entry for the class
            entry("GT3", 5.0, "Piet"),
            entry("GT3", 5.0, " - "),
        ]);
        assert_eq!(log.known_drivers(), 2);
        let (hit, ambiguous) = log.lookup("jan-jansen", Some("GT3"));
        assert_eq!((hit.unwrap().written_utc, ambiguous), (20.0, true));
        let (hit, ambiguous) = log.lookup("Jan Jansen", Some("GT4"));
        assert_eq!((hit.unwrap().file.as_str(), ambiguous), ("GT4", false));
        // Without a class from the game: the newest of all, and it is not sure
        let (hit, ambiguous) = log.lookup("Jan Jansen", None);
        assert_eq!((hit.unwrap().file.as_str(), ambiguous), ("GT4", true));
        assert_eq!(log.lookup("Jan Jansen", Some(" ")).0.unwrap().file, "GT4");
        assert_eq!(log.lookup("Piet", None), (Some(&entry("GT3", 5.0, "Piet")), false));
        assert_eq!(log.lookup("Piet", Some("LMP2")), (None, false));
        assert_eq!(log.lookup("Nobody", Some("GT3")), (None, false));

        log.start_session(2, &[]);
        assert_eq!(log.known_drivers(), 0);
        assert!(AiLapLog::read_files(None).is_empty() && AiLapLog::read_files(Some(Path::new("no_such_folder_pitcrew"))).is_empty());
    }

    fn practice(cars: &[(&str, i32, f32, f32)]) -> TelemetryData {
        TelemetryData {
            session_state: SessionState::Practice,
            track_length: 4000.0,
            position: 1,
            participants: cars
                .iter()
                .enumerate()
                .map(|(i, (name, laps, last, dist))| ParticipantData {
                    is_active: true,
                    name: name.to_string(),
                    laps_completed: *laps,
                    last_lap_time: *last,
                    current_lap_distance: *dist,
                    speed: 50.0,
                    race_position: i as i32 + 1,
                    race_state: RaceState::Racing,
                    ..Default::default()
                })
                .collect(),
            ..Default::default()
        }
    }

    #[test]
    fn a_lap_waits_two_seconds_for_its_time_and_a_restart_forgets() {
        let mut log = AiLapLog::new();
        log.start_session(5, &[]);
        // Joined halfway through a lap: its time is the game's, but the lap was not watched whole
        assert!(log.frame(&practice(&[("A", 3, 90.0, 100.0), ("B", 3, 91.0, 130.0)]), 0.0).is_empty());
        assert!(log.frame(&practice(&[("A", 3, 90.0, 3900.0), ("B", 3, 91.0, 3930.0)]), 1.0).is_empty());
        // A's counter moves, the time follows half a second later
        assert!(log.frame(&practice(&[("A", 4, 90.0, 10.0), ("B", 3, 91.0, 3990.0)]), 2.0).is_empty());
        let shown = log.frame(&practice(&[("A", 4, 89.5, 40.0), ("B", 3, 91.0, 20.0)]), 2.5);
        assert_eq!(shown.len(), 1);
        let lap = &shown[0];
        assert_eq!((lap.driver_name.as_str(), lap.lap, lap.lap_time, lap.seen_whole, lap.session_type.as_str()), ("A", 4, 89.5, false, "Practice"));
        // Without a player name the player is the car on the player's position
        assert!(lap.is_player && lap.traffic == 1.0 && lap.position == 1 && lap.at_utc == 2.5);
        // No practice lap is a duel
        assert!(log.take_duels().is_empty());

        // B's counter moves and no time comes: after two seconds the lap is dropped, and the old time is not taken
        assert!(log.frame(&practice(&[("A", 4, 89.5, 100.0), ("B", 4, 91.0, 30.0)]), 3.0).is_empty());
        assert!(log.frame(&practice(&[("A", 4, 89.5, 200.0), ("B", 4, 91.0, 130.0)]), 5.5).is_empty());
        assert!(log.frame(&practice(&[("A", 4, 89.5, 300.0), ("B", 4, 90.2, 230.0)]), 6.0).is_empty(), "too late: whose time is it?");
        // The next lap of B is watched whole, and its time shows with the counter
        let next = log.frame(&practice(&[("A", 4, 89.5, 400.0), ("B", 5, 90.9, 5.0)]), 96.0);
        assert_eq!((next[0].driver_name.as_str(), next[0].lap, next[0].lap_time, next[0].seen_whole, next[0].is_player), ("B", 5, 90.9, true, false));

        // The counter goes back: a restart, the car starts again
        assert!(log.frame(&practice(&[("A", 0, 0.0, 0.0), ("B", 5, 90.9, 100.0)]), 97.0).is_empty());
        assert!(log.frame(&practice(&[]), 98.0).is_empty());
        // Two laps at once: not watched whole
        let skipped = log.frame(&practice(&[("A", 2, 88.0, 0.0), ("B", 5, 90.9, 200.0)]), 300.0);
        assert_eq!((skipped[0].lap, skipped[0].seen_whole), (2, false));
    }

    #[test]
    fn traffic_is_a_car_within_a_second_ahead_on_the_track() {
        let car = |dist: f32, speed: f32, pit: PitMode| ParticipantData { current_lap_distance: dist, speed, pit_mode: pit, ..Default::default() };
        let cars = [car(100.0, 50.0, PitMode::None), car(140.0, 50.0, PitMode::None), car(3990.0, 30.0, PitMode::None), car(120.0, 50.0, PitMode::InPit), car(-1.0, 50.0, PitMode::None)];
        let refs: Vec<&ParticipantData> = cars.iter().collect();
        // 40 m ahead at 50 m/s; nobody within 50 m of the second; the third has the first 110 m ahead over the line
        // (too far at 30 m/s); a car in the pits and one without a place are neither in traffic nor traffic
        assert_eq!(in_traffic(&refs, 4000.0), [true, false, false, false, false]);
        // A standing car reaches 10 m
        let slow = [car(3995.0, 0.0, PitMode::None), car(3.0, 0.0, PitMode::None)];
        assert_eq!(in_traffic(&slow.iter().collect::<Vec<_>>(), 4000.0), [true, false]);
        assert_eq!(in_traffic(&refs, 50.0), [false; 5], "no track length, no traffic");
    }

    #[test]
    fn times_are_kept_in_ticks() {
        assert_eq!((to_ticks(1.5), to_ticks(0.0), to_ticks(3.0)), (15_000_000, 0, 30_000_000));
        // Whole tenths of a second apart are exactly that far apart
        assert_eq!(seconds(to_ticks(17.0 * 0.1) - to_ticks(7.0 * 0.1)), 1.0);
        assert_eq!(AiLapLog::name_key("Jan-Jansen Jr."), "janjansenjr");
        assert!(AiDuelRecord { gap_after: -0.001, ..Default::default() }.passed() && !AiDuelRecord { gap_after: 0.001, ..Default::default() }.passed());
    }
}
