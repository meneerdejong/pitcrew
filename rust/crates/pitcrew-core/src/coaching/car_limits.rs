//! Port of `Coaching/CarLimits.cs`.

use std::collections::{BTreeMap, HashMap};
use std::fmt;
use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, MutexGuard, OnceLock};
use std::time::SystemTime;

use serde_json::Value;

use super::car_power::CarPower;
use super::shared::GripBand;

/// How much the measurement behind a [`CarLimit`] can carry.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord, Hash, Default)]
pub enum LimitConfidence {
    #[default]
    Low,
    Medium,
    High,
}

/// What one car holds in one game, measured: the cornering force and the braking it reaches at every speed, from the
/// telemetry of every PitCrew driver who drove it (Server/tools/archive/car_limits.py, run by the night on the
/// archive).
///
/// The coaches compare a driver with his own best pass, so a driver who never trusts the downforce never hears it:
/// his best is as careful as his worst. This is the other half, what the car itself can do as the game simulates it.
/// No game file is read for it; it is what the tyres did under the drivers, so a mod car has one as soon as it has
/// been driven.
///
/// Two measures, in m/s²:
///  - the stint measure per [`GripBand`], made exactly like `GripEnvelope` makes the driver's own (per lap the 90th
///    percentile, the median over the laps), so one can be divided by the other;
///  - a curve over the speed for cornering ([`lat_at`](Self::lat_at)) and braking ([`brake_at`](Self::brake_at)): how
///    the grip grows with the air over the car.
#[derive(Debug, Clone, PartialEq)]
pub struct CarLimit {
    pub game: String,
    /// The car, or empty for the record of a whole class.
    pub car: String,
    pub class: String,
    pub drivers: i32,
    pub sessions: i32,
    pub confidence: LimitConfidence,
    /// Not this car's own record but its class's (the car has been driven by too few).
    pub from_class: bool,
    /// The top speed seen (m/s), 0 when unknown.
    pub top_speed: f32,

    stint: [f32; 4],
    stint_sessions: [i32; 4],
    /// The cornering curve: (km/h, m/s²), rising speed.
    pub lat: Vec<(f32, f32)>,
    /// The braking curve: (km/h, m/s²), rising speed.
    pub brake: Vec<(f32, f32)>,

    /// Where the car runs when its tyres work (temperatures, pressures), or `None` when too few laps were measured.
    pub working: Option<CarWorkingRange>,

    /// The car's engine (power against engine speed, where to shift), or `None` when it was not measured well enough.
    /// Never on a class record.
    pub power: Option<Arc<CarPower>>,
}

impl Default for CarLimit {
    fn default() -> Self {
        Self {
            game: String::new(),
            car: String::new(),
            class: String::new(),
            drivers: 0,
            sessions: 0,
            confidence: LimitConfidence::Low,
            from_class: false,
            top_speed: 0.0,
            stint: [f32::NAN; 4],
            stint_sessions: [0; 4],
            lat: Vec::new(),
            brake: Vec::new(),
            working: None,
            power: None,
        }
    }
}

impl CarLimit {
    /// From this much more cornering at 200 than at 100 km/h the car counts as one with downforce.
    pub const AERO_CAR_FROM: f32 = 0.08;

    /// The stint measure in this band (m/s²), NaN when too few sessions got there.
    pub fn value(&self, band: GripBand) -> f32 {
        self.stint[band as usize]
    }

    /// How many sessions the stint measure of this band rests on.
    pub fn sessions_in(&self, band: GripBand) -> i32 {
        self.stint_sessions[band as usize]
    }

    pub(crate) fn set_stint(&mut self, band: GripBand, value: f32, sessions: i32) {
        self.stint[band as usize] = value;
        self.stint_sessions[band as usize] = sessions;
    }

    /// The cornering force the car holds at this speed (m/s²), NaN without a curve.
    pub fn lat_at(&self, kph: f32) -> f32 {
        Self::at(&self.lat, kph)
    }

    /// The cornering force the car holds at this speed where the road pushes back harder or less hard than on the
    /// flat: `vert_accel` is the car's vertical acceleration (m/s², up, without gravity: positive in a compression or
    /// on a banking, negative over a crest). The tyres hold in proportion to the load on them, so the flat-road limit
    /// grows by the car's grip without air (its low-speed limit over g) for every m/s² the road adds. Measured on the
    /// archive (10 November 2026): without this the compressions of Laguna Seca and Brands Hatch showed up to 124% of
    /// what the car holds, with it every corner of three circuits stays under 96%.
    pub fn holds_at(&self, kph: f32, vert_accel: f32) -> f32 {
        let flat = self.lat_at(kph);
        if flat.is_nan() || vert_accel.is_nan() || vert_accel == 0.0 {
            return flat;
        }
        let without_air = flat.min(self.lat_at(kph.min(90.0)));
        (0.3 * flat).max(flat + without_air / 9.81 * vert_accel)
    }

    /// The deceleration the car reaches on the brakes at this speed (m/s²), NaN without a curve.
    pub fn brake_at(&self, kph: f32) -> f32 {
        Self::at(&self.brake, kph)
    }

    /// The fastest speed the cornering curve was measured at (km/h), 0 without a curve.
    pub fn lat_measured_to(&self) -> f32 {
        self.lat.last().map_or(0.0, |p| p.0)
    }

    /// What the air adds: how much more the car corners at `fast_kph` (200 in the C# default) than at 100 km/h, as a
    /// share of the latter (0.15 = 15% more). NaN when the car was not measured that fast. A car with wings is known
    /// by this, not by its class name: a Formula Vee has none, a Group C car a lot.
    pub fn aero_gain_at(&self, fast_kph: f32) -> f32 {
        if self.lat.len() < 3 || self.lat_measured_to() < fast_kph - 15.0 {
            return f32::NAN;
        }
        let (slow, fast) = (self.lat_at(100.0), self.lat_at(fast_kph));
        if slow > 1.0 {
            fast / slow - 1.0
        } else {
            f32::NAN
        }
    }

    /// [`aero_gain_at`](Self::aero_gain_at) 200 km/h.
    pub fn aero_gain(&self) -> f32 {
        self.aero_gain_at(200.0)
    }

    /// The same for the brakes: how much harder the car stops at speed than at 100 km/h.
    pub fn brake_aero_gain_at(&self, fast_kph: f32) -> f32 {
        if self.brake.len() < 3 || self.brake[self.brake.len() - 1].0 < fast_kph - 15.0 {
            return f32::NAN;
        }
        let (slow, fast) = (self.brake_at(100.0), self.brake_at(fast_kph));
        if slow > 1.0 {
            fast / slow - 1.0
        } else {
            f32::NAN
        }
    }

    /// [`brake_aero_gain_at`](Self::brake_aero_gain_at) 200 km/h.
    pub fn brake_aero_gain(&self) -> f32 {
        self.brake_aero_gain_at(200.0)
    }

    /// The car gains real grip from the air (true), does not (false), or was never measured fast enough (`None`).
    pub fn has_downforce(&self) -> Option<bool> {
        let gain = self.aero_gain();
        if gain.is_nan() {
            None
        } else {
            Some(gain >= Self::AERO_CAR_FROM)
        }
    }

    /// The table straight between its points, flat outside them.
    fn at(table: &[(f32, f32)], kph: f32) -> f32 {
        if table.is_empty() {
            return f32::NAN;
        }
        if kph <= table[0].0 {
            return table[0].1;
        }
        for i in 1..table.len() {
            if kph > table[i].0 {
                continue;
            }
            let (k0, y0) = table[i - 1];
            let (k1, y1) = table[i];
            return if k1 > k0 { y0 + (y1 - y0) * (kph - k0) / (k1 - k0) } else { y1 };
        }
        table[table.len() - 1].1
    }
}

impl fmt::Display for CarLimit {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        // The C# writes these with the custom format "0.0" (seven digits, a five going up), not with F1
        let one = |band: GripBand| crate::dotnet::number::custom_f32(self.value(band), 1, 1, 1);
        write!(
            f,
            "{} / {}{}: {} drivers, {} sessions, {:?}; slow {} medium {} fast {} braking {} m/s²",
            self.game,
            if !self.car.is_empty() { self.car.clone() } else { format!("class {}", self.class) },
            if self.from_class { " (class)" } else { "" },
            self.drivers,
            self.sessions,
            self.confidence,
            one(GripBand::Slow),
            one(GripBand::Medium),
            one(GripBand::Fast),
            one(GripBand::Braking)
        )
    }
}

/// The spread of a measure over the laps on which the tyres worked: a tenth of them below Low, half below Typical, a
/// tenth above High.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct WorkingSpread {
    pub low: f32,
    pub typical: f32,
    pub high: f32,
}

/// Where a car runs when it is working: the tyre temperature in the corners and the pressure on the laps that came
/// within 3% of the session's best grip, in the units the game gives them (the same the driver's own telemetry is
/// in). A road tyre on a Caterham works at 40-55 degrees, a GT3 slick at 65-85, a Formula 1 tyre near 100: one "cold
/// under 70" for all of them was wrong for most (measured over the archive, 10 November 2026).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct CarWorkingRange {
    /// How many working laps this rests on.
    pub laps: i32,
    pub temp_front: Option<WorkingSpread>,
    pub temp_rear: Option<WorkingSpread>,
    pub pressure_front: Option<WorkingSpread>,
    pub pressure_rear: Option<WorkingSpread>,
    /// Under this front temperature the grip is clearly gone (NaN: no cold edge found in the laps).
    pub cold_below: f32,
    /// What it costs just under that edge, in percent of the grip.
    pub cold_costs: f32,
}

impl CarWorkingRange {
    /// Both axles' tyre temperature spreads are known.
    pub fn has_temps(&self) -> bool {
        self.temp_front.is_some() && self.temp_rear.is_some()
    }
}

/// The set the app ships with (Coaching/CarLimits/car_limits.json in the C# tree).
const SHIPPED: &str = include_str!("../../../../../PitCrew.Core/Coaching/CarLimits/car_limits.json");

/// A set of car limits as read: the records in the order of the file (a record given twice counts once, as its last
/// version, in the place of the first), and where each one is by game and name.
#[derive(Debug, Default)]
struct Table {
    records: Vec<Arc<CarLimit>>,
    by_key: HashMap<String, usize>,
}

impl Table {
    fn put(&mut self, key: String, limit: CarLimit) {
        match self.by_key.get(&key) {
            Some(&i) => self.records[i] = Arc::new(limit),
            None => {
                self.by_key.insert(key, self.records.len());
                self.records.push(Arc::new(limit));
            }
        }
    }

    fn get(&self, key: &str) -> Option<&Arc<CarLimit>> {
        self.by_key.get(key).map(|&i| &self.records[i])
    }
}

struct State {
    loaded: bool,
    cars: Table,
    classes: Table,
    file: Option<PathBuf>,
    file_stamp: Option<SystemTime>,
    generated: String,
}

static STATE: OnceLock<Mutex<State>> = OnceLock::new();

/// The car limits the app knows: the set it ships with (embedded, Coaching/CarLimits/car_limits.json) and, when there
/// is one, a newer file from the night ([`use_file`](Self::use_file): %LOCALAPPDATA%/PitCrew/Reference/car-limits.json,
/// written by the archive on the owner's PC and by a player's own PitCrew.Night). The newer of the two by its
/// 'generated' stamp is used.
pub struct CarLimits;

impl CarLimits {
    /// When the set in use was made (ISO date and time), empty without one.
    pub fn generated() -> String {
        Self::load().generated.clone()
    }

    /// How many cars the set in use holds.
    pub fn count() -> usize {
        Self::load().cars.records.len()
    }

    /// A file that may hold a newer set than the one the app ships with; read again when it changes. `None`: only the
    /// shipped set.
    pub fn use_file(path: Option<&Path>) {
        let mut state = Self::state();
        let same = match (&state.file, path) {
            (None, None) => true,
            (Some(a), Some(b)) => a.to_string_lossy().to_uppercase() == b.to_string_lossy().to_uppercase(),
            _ => false,
        };
        if same {
            return;
        }
        state.file = path.map(Path::to_path_buf);
        state.loaded = false;
    }

    /// The limit of this car in this game: its own record when enough drove it, else its class's, else `None`. A
    /// class record is the mean car of that class, so it says less about one car (the app only uses it for what a
    /// whole class shares: whether it has downforce, roughly how hard it brakes).
    pub fn find(game: &str, car: &str, car_class: &str) -> Option<Arc<CarLimit>> {
        let state = Self::load();
        let own = state.cars.get(&Self::key(game, car));
        if let Some(own) = own {
            if own.confidence >= LimitConfidence::Medium {
                return Some(Arc::clone(own));
            }
        }
        if !car_class.trim().is_empty() {
            if let Some(class) = state.classes.get(&Self::key(game, car_class)) {
                if class.confidence >= LimitConfidence::Medium {
                    return Some(Arc::clone(class));
                }
            }
        }
        own.cloned()
    }

    /// The engine of this car in this game, or `None` when it has none. Always the car's own record: an engine is not
    /// shared by a class, and it can be well measured (many full-throttle frames) on a car too few drove for a grip
    /// limit.
    pub fn power(game: &str, car: &str) -> Option<Arc<CarPower>> {
        Self::load().cars.get(&Self::key(game, car)).and_then(|own| own.power.clone())
    }

    /// Every car of the set in use (for the tests and the tools).
    pub fn all() -> Vec<Arc<CarLimit>> {
        Self::load().cars.records.clone()
    }

    /// The records of a set given as text (the format car_limits.py writes), cars first, then classes: for the tools.
    /// An error when the text is no JSON or a number in it is not one (the C# throws there).
    pub fn read_set(json: &str) -> Result<Vec<Arc<CarLimit>>, String> {
        let root: Value = serde_json::from_str(json).map_err(|e| e.to_string())?;
        let (mut cars, mut classes) = (Table::default(), Table::default());
        Self::parse(&root, &mut cars, &mut classes)?;
        Ok(cars.records.into_iter().chain(classes.records).collect())
    }

    fn key(a: &str, b: &str) -> String {
        format!("{}\n{}", a.trim().to_lowercase(), b.trim().to_lowercase())
    }

    fn state() -> MutexGuard<'static, State> {
        STATE
            .get_or_init(|| {
                Mutex::new(State {
                    loaded: false,
                    cars: Table::default(),
                    classes: Table::default(),
                    file: None,
                    file_stamp: None,
                    generated: String::new(),
                })
            })
            .lock()
            .unwrap_or_else(|poisoned| poisoned.into_inner())
    }

    fn load() -> MutexGuard<'static, State> {
        let mut state = Self::state();
        let stamp = state.file.as_deref().and_then(|f| std::fs::metadata(f).and_then(|m| m.modified()).ok());
        let file_there = state.file.as_deref().is_some_and(Path::is_file);
        if state.loaded && (state.file.is_none() || !file_there || stamp == state.file_stamp) {
            return state;
        }
        let (mut cars, mut classes) = (Table::default(), Table::default());
        let mut generated = String::new();
        // A shipped set that does not read leaves what was read of it, without a stamp
        if let Ok(root) = serde_json::from_str::<Value>(SHIPPED) {
            if let Ok(stamp) = Self::parse(&root, &mut cars, &mut classes) {
                generated = stamp;
            }
        }
        if let (true, Some(file)) = (file_there, state.file.clone()) {
            state.file_stamp = stamp;
            if let Some(root) = std::fs::read_to_string(&file).ok().and_then(|text| {
                serde_json::from_str::<Value>(text.trim_start_matches('\u{feff}')).ok()
            }) {
                let (mut new_cars, mut new_classes) = (Table::default(), Table::default());
                if let Ok(stamp) = Self::parse(&root, &mut new_cars, &mut new_classes) {
                    // ISO stamps compare as text. A file older than the shipped set (an old night after an app
                    // update) loses.
                    if !new_cars.records.is_empty() && stamp.as_str() >= generated.as_str() {
                        cars = new_cars;
                        classes = new_classes;
                        generated = stamp;
                    }
                }
            }
        }
        state.cars = cars;
        state.classes = classes;
        state.generated = generated;
        state.loaded = true;
        state
    }

    /// Reads a set (the format car_limits.py writes) into the two tables; returns its 'generated' stamp.
    fn parse(root: &Value, cars: &mut Table, classes: &mut Table) -> Result<String, String> {
        let generated = root.get("generated").and_then(Value::as_str).unwrap_or("").to_string();
        if let Some(list) = root.get("cars").and_then(Value::as_array) {
            for e in list {
                if let Some(limit) = Self::record(e, false)? {
                    if !limit.car.is_empty() {
                        cars.put(Self::key(&limit.game, &limit.car), limit);
                    }
                }
            }
        }
        if let Some(list) = root.get("classes").and_then(Value::as_array) {
            for e in list {
                if let Some(limit) = Self::record(e, true)? {
                    if !limit.class.is_empty() {
                        classes.put(Self::key(&limit.game, &limit.class), limit);
                    }
                }
            }
        }
        Ok(generated)
    }

    fn working_range(e: &Value) -> Result<Option<CarWorkingRange>, String> {
        let Some(w) = e.get("working").filter(|w| w.is_object()) else {
            return Ok(None);
        };
        let spread = |key: &str| -> Result<Option<WorkingSpread>, String> {
            let Some(s) = w.get(key).and_then(Value::as_array).filter(|s| s.len() >= 3) else {
                return Ok(None);
            };
            let (low, mid, high) = (single(&s[0])?, single(&s[1])?, single(&s[2])?);
            Ok(if low.is_finite() && high.is_finite() && low > 0.0 && mid >= low && high >= mid {
                Some(WorkingSpread { low, typical: mid, high })
            } else {
                None
            })
        };
        let number = |key: &str| w.get(key).filter(|v| v.is_number()).map_or(Ok(f32::NAN), single);
        let laps = match w.get("laps").filter(|v| v.is_number()) {
            Some(n) => int32(n)?,
            None => 0,
        };
        Ok(Some(CarWorkingRange {
            laps,
            temp_front: spread("temp_front")?,
            temp_rear: spread("temp_rear")?,
            pressure_front: spread("pressure_front")?,
            pressure_rear: spread("pressure_rear")?,
            cold_below: number("cold_below")?,
            cold_costs: number("cold_costs")?,
        }))
    }

    /// The 'power' record of a car (car_power.py): the curve as two lists, the ratios and the night's shift points
    /// per gear.
    fn engine(e: &Value) -> Result<Option<CarPower>, String> {
        let Some(p) = e.get("power").filter(|p| p.is_object()) else {
            return Ok(None);
        };
        let (Some(rpm), Some(wkg)) = (p.get("rpm").and_then(Value::as_array), p.get("wkg").and_then(Value::as_array))
        else {
            return Ok(None);
        };
        if rpm.len() != wkg.len() {
            return Ok(None);
        }
        let mut curve: Vec<(f32, f32)> = Vec::with_capacity(rpm.len());
        for i in 0..rpm.len() {
            if !rpm[i].is_number() || !wkg[i].is_number() {
                continue;
            }
            let (r, w) = (single(&rpm[i])?, single(&wkg[i])?);
            if r.is_finite() && w.is_finite() && w > 0.0 && curve.last().map_or(true, |last| r > last.0) {
                curve.push((r, w));
            }
        }
        if curve.len() < 6 {
            return Ok(None);
        }
        let f = |key: &str| p.get(key).filter(|v| v.is_number()).map_or(Ok(0.0), single);
        let mut gears = BTreeMap::new();
        if let Some(g) = p.get("gears").and_then(Value::as_object) {
            for (name, value) in g {
                if let (Some(gear), true) = (whole_number(name), value.is_number()) {
                    let k = single(value)?;
                    if k.is_finite() && k > 0.0 {
                        gears.insert(gear, k);
                    }
                }
            }
        }
        let mut shift = BTreeMap::new();
        if let Some(s) = p.get("shift").and_then(Value::as_object) {
            for (name, value) in s {
                if let (Some(gear), true) = (whole_number(name), value.is_number()) {
                    shift.insert(gear, single(value)?.round_ties_even() as i32);
                }
            }
        }
        let to = f("rpm_to")?;
        Ok(Some(CarPower {
            rpm_to: if to > 0.0 { to } else { curve[curve.len() - 1].0 },
            curve,
            peak_rpm: f("peak_rpm")?,
            peak_wkg: f("peak_wkg")?,
            from_game: p.get("source").and_then(Value::as_str) == Some("torque"),
            sessions: match p.get("sessions").filter(|v| v.is_number()) {
                Some(n) => int32(n)?,
                None => 0,
            },
            confidence: confidence(p.get("confidence").and_then(Value::as_str).unwrap_or("")),
            gears,
            night_shift: shift,
        }))
    }

    fn record(e: &Value, from_class: bool) -> Result<Option<CarLimit>, String> {
        let s = |key: &str| e.get(key).and_then(Value::as_str).unwrap_or("").to_string();
        let i = |key: &str| e.get(key).filter(|v| v.is_number()).map_or(Ok(0), int32);
        let f = |key: &str| e.get(key).filter(|v| v.is_number()).map_or(Ok(0.0), single);
        let table = |key: &str| -> Result<Vec<(f32, f32)>, String> {
            let mut table: Vec<(f32, f32)> = Vec::new();
            let Some(rows) = e.get(key).and_then(Value::as_array) else {
                return Ok(table);
            };
            for row in rows {
                let Some(row) = row.as_array().filter(|r| r.len() >= 2) else {
                    continue;
                };
                let (kph, accel) = (single(&row[0])?, single(&row[1])?);
                if kph.is_finite() && accel.is_finite() && accel > 0.0 && table.last().map_or(true, |last| kph > last.0) {
                    table.push((kph, accel));
                }
            }
            Ok(table)
        };

        let game = s("game");
        if game.is_empty() {
            return Ok(None);
        }
        let mut limit = CarLimit {
            game,
            car: if from_class { String::new() } else { s("car") },
            class: s("class"),
            drivers: i("drivers")?,
            sessions: i("sessions")?,
            confidence: confidence(&s("confidence")),
            from_class,
            top_speed: f("top_speed")?,
            lat: table("lat")?,
            brake: table("brake")?,
            working: Self::working_range(e)?,
            power: if from_class { None } else { Self::engine(e)?.map(Arc::new) },
            ..Default::default()
        };
        if let Some(stint) = e.get("stint").filter(|v| v.is_object()) {
            for (name, band) in [
                ("slow", GripBand::Slow),
                ("medium", GripBand::Medium),
                ("fast", GripBand::Fast),
                ("braking", GripBand::Braking),
            ] {
                if let Some(pair) = stint.get(name).and_then(Value::as_array).filter(|p| p.len() >= 2) {
                    let value = single(&pair[0])?;
                    if value.is_finite() && value > 0.0 {
                        limit.set_stint(band, value, int32(&pair[1])?);
                    }
                }
            }
        }
        Ok(Some(limit))
    }
}

fn confidence(text: &str) -> LimitConfidence {
    match text {
        "high" => LimitConfidence::High,
        "medium" => LimitConfidence::Medium,
        _ => LimitConfidence::Low,
    }
}

/// `GetSingle`: the number as a float; an error when it is no number (the C# throws).
fn single(v: &Value) -> Result<f32, String> {
    v.as_f64().map(|x| x as f32).ok_or_else(|| format!("{v} is no number"))
}

/// `GetInt32`: a whole number; an error otherwise.
fn int32(v: &Value) -> Result<i32, String> {
    v.as_i64().and_then(|x| i32::try_from(x).ok()).ok_or_else(|| format!("{v} is no whole number"))
}

/// `int.TryParse(name, NumberStyles.Integer, InvariantCulture)`: a gear number as the name of a member.
fn whole_number(name: &str) -> Option<i32> {
    name.trim().parse::<i32>().ok()
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    fn near(v: f32, target: f32, tol: f32) -> bool {
        !v.is_nan() && (v - target).abs() <= tol
    }

    // tools/limit-test: a made-up car, 17 m/s² in slow corners, 20 in fast ones, 16 on the brakes
    pub(crate) const TEST_SET: &str = r#"
{"version":1,"generated":"2026-11-10T00:00:00Z","cars":[
 {"game":"Test","car":"Test GT","class":"GT","sessions":40,"drivers":8,"confidence":"high","top_speed":75,
  "stint":{"slow":[17.0,30],"medium":[17.5,30],"fast":[20.0,25],"braking":[16.0,30]},
  "working":{"laps":200,"temp_front":[64.6,78.6,85.6],"temp_rear":[62.7,79.9,87.6],"pressure_front":[192.1,197.6,205.6],"pressure_rear":[189.5,197.6,208.6],"cold_below":60.0,"cold_costs":3.6},
  "lat":[[50,14.0],[70,17.0],[110,17.4],[150,18.5],[190,19.8],[230,21.0]],
  "brake":[[70,13.5],[110,15.5],[150,16.2],[190,17.0],[230,17.8]]},
 {"game":"Test","car":"Test Low","class":"GT","sessions":3,"drivers":1,"confidence":"low",
  "stint":{"slow":[17.0,3],"medium":[17.5,3],"fast":[20.0,3],"braking":[16.0,3]},"lat":[[70,17.0],[110,17.4],[150,18.5]]}],
 "classes":[{"game":"Test","class":"GT","sessions":43,"drivers":9,"confidence":"high",
  "stint":{"slow":[17.0,33],"medium":[17.5,33],"fast":[20.0,28],"braking":[16.0,33]},"lat":[[70,17.0],[110,17.4],[150,18.5],[190,19.8],[230,21.0]]}]}
"#;

    #[test]
    fn a_set_reads_into_cars_and_classes() {
        let set = CarLimits::read_set(TEST_SET).unwrap();
        assert_eq!(set.len(), 3);
        let car = set.iter().find(|c| c.car == "Test GT").unwrap();
        let low = set.iter().find(|c| c.car == "Test Low").unwrap();
        let class = set.iter().find(|c| c.from_class).unwrap();
        assert_eq!((car.drivers, car.sessions, car.confidence, car.top_speed), (8, 40, LimitConfidence::High, 75.0));
        assert_eq!((class.car.as_str(), class.class.as_str()), ("", "GT"));
        assert_eq!(car.value(GripBand::Fast), 20.0);
        assert_eq!(car.sessions_in(GripBand::Fast), 25);
        assert!(CarLimit::default().value(GripBand::Slow).is_nan());
        // The table is straight between its points, and flat outside them
        assert!(near(car.lat_at(90.0), 17.2, 0.01) && near(car.lat_at(170.0), 19.15, 0.01));
        assert!(near(car.lat_at(20.0), 14.0, 0.01) && near(car.lat_at(300.0), 21.0, 0.01));
        assert!(near(car.brake_at(200.0), 17.2, 0.01) && near(car.brake_at(80.0), 14.0, 0.01));
        assert_eq!(car.lat_measured_to(), 230.0);
        // Downforce: 15% more cornering at 200 than at 100
        assert!(near(car.aero_gain(), 20.1 / 17.3 - 1.0, 0.01), "{}", car.aero_gain());
        assert_eq!(car.has_downforce(), Some(true));
        assert!(car.brake_aero_gain() > 0.1);
        // A car not measured fast has no downforce verdict
        assert_eq!(low.has_downforce(), None);
        assert!(low.aero_gain().is_nan() && low.brake_aero_gain().is_nan() && low.brake_at(100.0).is_nan());
        // The working range is read
        let working = car.working.unwrap();
        assert_eq!((working.laps, working.cold_below), (200, 60.0));
        assert!(working.has_temps() && near(working.pressure_front.unwrap().typical, 197.6, 0.01));
        assert!(low.working.is_none());
        // Over a crest the car holds less than on the flat, in a compression more
        assert!(car.holds_at(130.0, -3.0) < car.lat_at(130.0) && car.holds_at(130.0, 3.0) > car.lat_at(130.0));
        assert_eq!(car.holds_at(130.0, 0.0), car.lat_at(130.0));
        assert_eq!(car.holds_at(130.0, f32::NAN), car.lat_at(130.0));
        // 17.95 on the flat at 130 km/h, and the grip without air (17.2 at 90 km/h) over g for every m/s² the road adds
        assert!(near(car.holds_at(130.0, 3.0), 17.95 + 17.2 / 9.81 * 3.0, 0.01), "{}", car.holds_at(130.0, 3.0));
        assert!(near(car.holds_at(130.0, -100.0), 0.3 * 17.95, 0.01));
        assert_eq!(
            car.to_string(),
            "Test / Test GT: 8 drivers, 40 sessions, High; slow 17.0 medium 17.5 fast 20.0 braking 16.0 m/s²"
        );
        assert!(class.to_string().starts_with("Test / class GT (class): 9 drivers"));
    }

    #[test]
    fn what_is_no_set_is_an_error_or_reads_as_nothing() {
        assert!(CarLimits::read_set("{\"cars\":[").is_err());
        assert!(CarLimits::read_set(r#"{"cars":[{"game":"X","car":"Y","lat":[["fast",1]]}]}"#).is_err());
        assert!(CarLimits::read_set("[1,2,3]").unwrap().is_empty());
        // A record without a game or a name is left out; a curve that is no list of rows is empty
        let set = CarLimits::read_set(
            r#"{"cars":[{"car":"No Game"},{"game":"X"},{"game":"X","car":"Y","confidence":"medium",
                "lat":{"a0":15.0,"table":[[50,15.0]]},"brake":[[50,10],[40,11],[60,-1],[70,12],[80]]}]}"#,
        )
        .unwrap();
        assert_eq!(set.len(), 1);
        assert!(set[0].lat.is_empty());
        assert_eq!(set[0].brake, vec![(50.0, 10.0), (70.0, 12.0)]);
        // The same car twice counts once, as its last version
        let twice = CarLimits::read_set(r#"{"cars":[{"game":"X","car":"Y","drivers":1},{"game":"x","car":" y ","drivers":2}]}"#).unwrap();
        assert_eq!(twice.len(), 1);
        assert_eq!(twice[0].drivers, 2);
    }

    /// Everything that looks at the set in use, in one test: the set is shared by the whole program.
    #[test]
    fn the_shipped_set_and_a_newer_file() {
        // ── The set the app ships with (tools/limit-test) ──
        assert!(CarLimits::count() >= 300, "{}", CarLimits::count());
        assert!(CarLimits::generated().starts_with("20"), "{}", CarLimits::generated());
        let gt3 = CarLimits::find("Automobilista 2", "Porsche 992 GT3 R", "GT3_Gen2").expect("a car many drove");
        assert!(!gt3.from_class && gt3.confidence == LimitConfidence::High, "{gt3}");
        let slow_g = gt3.value(GripBand::Slow) / 9.81;
        assert!(slow_g > 1.6 && slow_g < 2.0, "{slow_g}");
        assert!(gt3.lat_at(200.0) > gt3.lat_at(100.0) && gt3.has_downforce() == Some(true));
        assert!(gt3.brake_at(200.0) > gt3.brake_at(100.0));
        let typical = gt3.working.and_then(|w| w.temp_front).map(|s| s.typical).unwrap();
        assert!(typical > 60.0 && typical < 95.0, "{typical}");
        let again = CarLimits::find("automobilista 2", " porsche 992 gt3 r ", "").unwrap();
        assert!(Arc::ptr_eq(&gt3, &again), "the name is found whatever the case and spaces");
        let vee = CarLimits::find("Automobilista 2", "Formula Vee Gen2", "F-Vee_Gen2").expect("the Vee");
        assert_ne!(vee.has_downforce(), Some(true), "{}", vee.aero_gain());
        assert!(vee.working.and_then(|w| w.temp_front).map(|s| s.typical).unwrap() < 60.0);
        let unknown = CarLimits::find("Automobilista 2", "A car nobody drove yet", "GT3_Gen2").expect("the class");
        assert!(unknown.from_class && unknown.car.is_empty());
        assert!(CarLimits::find("Some Other Game", "Porsche 992 GT3 R", "GT3_Gen2").is_none());
        let all = CarLimits::all();
        assert_eq!(all.len(), CarLimits::count());
        for c in all.iter().filter(|c| c.confidence >= LimitConfidence::Medium) {
            assert!(c.lat_at(100.0).is_nan() || c.lat_at(100.0) > 0.4 * 9.81, "{c}");
        }
        assert!(!all.iter().any(|c| matches!(c.game.as_str(), "DiRT Rally 2.0" | "Richard Burns Rally" | "Assetto Corsa Rally")));

        // ── The engines in it ──
        let engines: Vec<_> = all.iter().filter(|c| c.power.is_some()).collect();
        assert!(engines.len() >= 120, "{}", engines.len());
        let (mut pairs, mut off) = (0, Vec::new());
        for c in &engines {
            let p = c.power.as_ref().unwrap();
            assert!(p.confidence >= LimitConfidence::Medium, "{c}");
            let n = p.curve.len();
            // The curve's points are the middles of its steps, so the last one may lie up to a step past the top
            assert!(
                n >= 6 && p.peak_wkg > 20.0 && p.rpm_to >= p.curve[0].0 && p.curve[n - 1].0 <= p.rpm_to + (p.curve[n - 1].0 - p.curve[n - 2].0),
                "{} / {}: {p}",
                c.game,
                c.car
            );
            // Every shift point the night worked out, worked out again here from the same file with the same ratios
            for (&gear, &k) in &p.gears {
                let Some(&next) = p.gears.get(&(gear + 1)) else { continue };
                pairs += 1;
                let mine = p.shift_rpm(next / k);
                let theirs = p.night_shift.get(&gear);
                match (mine, theirs) {
                    (None, None) => {}
                    (Some(m), Some(&t)) if (m - t as f32).abs() <= 50.0 => {}
                    _ => off.push(format!("{} / {} gear {gear}: app {mine:?}, night {theirs:?}", c.game, c.car)),
                }
            }
        }
        assert!(pairs > 400 && off.is_empty(), "{pairs} gear pairs, {} differ, e.g. {:?}", off.len(), off.first());
        let trainer = CarLimits::power("Automobilista 2", "Formula Trainer").expect("the Formula Trainer's engine");
        assert_eq!(trainer.confidence, LimitConfidence::High);
        let early = trainer.shift_rpm(trainer.gears[&3] / trainer.gears[&2]).expect("past its best before the limiter");
        assert!(early < trainer.rpm_to - 300.0, "{trainer}");
        assert!(trainer.from_game);
        let cup = CarLimits::power("Automobilista 2", "Porsche 992 GT3 R").unwrap();
        assert!(cup.gears.iter().all(|(g, k)| cup.gears.get(&(g + 1)).map_or(true, |next| cup.shift_rpm(next / k).is_none())), "{cup}");
        assert!(CarLimits::power("Automobilista 2", "A car nobody drove yet").is_none());

        // ── A newer file from the night (tools/reference-sync-test) ──
        let folder = std::env::temp_dir().join(format!("pitcrew-rust-car-limits-{}", std::process::id()));
        std::fs::create_dir_all(&folder).unwrap();
        let file = folder.join("car-limits.json");
        let newer = r#"{"version":1,"generated":"2099-01-01T00:00:00Z","cars":[{"game":"Sim","car":"GT3","sessions":20,"drivers":6,"confidence":"high",
            "lat":{"a0":15.0,"k":0.0,"table":[[50,15.0],[100,15.0],[150,15.0],[200,15.0]]}}]}"#;
        std::fs::write(&file, newer).unwrap();
        CarLimits::use_file(Some(&file));
        assert_eq!(CarLimits::find("Sim", "GT3", "").map(|c| c.confidence), Some(LimitConfidence::High));
        assert!(CarLimits::generated().starts_with("2099"));
        assert_eq!(CarLimits::count(), 1);
        // A file older than the shipped set loses, and so does one that does not read
        let other = folder.join("old.json");
        std::fs::write(&other, newer.replace("2099", "1999")).unwrap();
        CarLimits::use_file(Some(&other));
        assert!(CarLimits::find("Sim", "GT3", "").is_none() && CarLimits::count() >= 300);
        std::fs::write(&other, "{\"cars\":[").unwrap();
        CarLimits::use_file(Some(&file));
        CarLimits::use_file(Some(&other));
        assert!(CarLimits::count() >= 300);
        CarLimits::use_file(Some(&folder.join("not there.json")));
        assert!(CarLimits::count() >= 300);
        CarLimits::use_file(None);
        assert!(CarLimits::find("Sim", "GT3", "").is_none() && CarLimits::count() >= 300);
        let _ = std::fs::remove_dir_all(&folder);
    }
}
