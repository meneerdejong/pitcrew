//! Port of `Coaching/TrackCornerMap.cs`.

use std::f32::consts::PI;
use std::fmt;
use std::sync::OnceLock;

use regex::Regex;
use serde::de::{self, Deserializer, Visitor};
use serde::{Deserialize, Serialize, Serializer};

use super::shared::{trace_flags, TraceView, TRACE_STEP};
use super::text::fixed;
use super::track_guides::TrackGuides;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
#[repr(i32)]
pub enum TurnKind {
    #[default]
    Hairpin = 0,
    Slow = 1,
    Medium = 2,
    Fast = 3,
}

impl TurnKind {
    fn name(self) -> &'static str {
        match self {
            TurnKind::Hairpin => "Hairpin",
            TurnKind::Slow => "Slow",
            TurnKind::Medium => "Medium",
            TurnKind::Fast => "Fast",
        }
    }

    fn from_number(n: i64) -> Option<TurnKind> {
        match n {
            0 => Some(TurnKind::Hairpin),
            1 => Some(TurnKind::Slow),
            2 => Some(TurnKind::Medium),
            3 => Some(TurnKind::Fast),
            _ => None,
        }
    }
}

/// Written by name, as `JsonStringEnumConverter` does.
impl Serialize for TurnKind {
    fn serialize<S: Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        serializer.serialize_str(self.name())
    }
}

/// Read by name (whatever the capitals) or by number, as `JsonStringEnumConverter` does.
impl<'de> Deserialize<'de> for TurnKind {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<TurnKind, D::Error> {
        struct KindVisitor;
        impl<'de> Visitor<'de> for KindVisitor {
            type Value = TurnKind;
            fn expecting(&self, f: &mut fmt::Formatter) -> fmt::Result {
                f.write_str("a turn kind by name or number")
            }
            fn visit_str<E: de::Error>(self, v: &str) -> Result<TurnKind, E> {
                [TurnKind::Hairpin, TurnKind::Slow, TurnKind::Medium, TurnKind::Fast]
                    .into_iter()
                    .find(|k| k.name().eq_ignore_ascii_case(v.trim()))
                    .or_else(|| v.trim().parse::<i64>().ok().and_then(TurnKind::from_number))
                    .ok_or_else(|| E::custom(format!("no turn kind '{v}'")))
            }
            fn visit_i64<E: de::Error>(self, v: i64) -> Result<TurnKind, E> {
                TurnKind::from_number(v).ok_or_else(|| E::custom(format!("no turn kind {v}")))
            }
            fn visit_u64<E: de::Error>(self, v: u64) -> Result<TurnKind, E> {
                self.visit_i64(i64::try_from(v).unwrap_or(-1))
            }
        }
        deserializer.deserialize_any(KindVisitor)
    }
}

/// One corner on the map: its number as said, its name, and turn-in, apex and exit in metres along the lap.
#[derive(Debug, Clone, PartialEq)]
pub struct DrawnCorner {
    pub label: i32,
    pub name: String,
    pub start: f32,
    pub apex: f32,
    pub end: f32,
}

/// One corner on the track: where it starts and ends, the direction, how far it turns and how fast it goes.
///
/// `segment_start` is where this corner's stretch of time begins: just before the brake point (or the point where the
/// throttle is lifted). The stretch runs to the start of the next one, so the straight after the corner counts with
/// it. That way the time a bad exit costs on the straight belongs to the corner that caused it - "entry is cause, exit
/// is consequence".
///
/// Saved with the C# property names (`Number`, `Start`, ... `GroupedWithNext`).
#[derive(Debug, Clone, PartialEq, Default, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct TrackTurn {
    pub number: i32,
    pub start: f32,
    pub end: f32,
    pub apex: f32,
    pub left: bool,
    pub angle_deg: f32,
    pub min_speed_kph: f32,
    pub kind: TurnKind,
    pub segment_start: f32,

    /// How the reference lap gets here: braking, a lift, or out of the corner before without full throttle in between
    /// ("linked to the previous one", the second part of a chicane). None of the three: flat out.
    pub braked: bool,
    pub lifted: bool,
    pub linked: bool,

    /// The corner's real name (from the server), when there is one.
    pub name: Option<String>,

    /// The circuit's own number for this corner (from the track guide, TrackGuides.OfficialNumbers), or `None`.
    /// `number` stays the map's own key (history, focus, runs); the label is what the driver hears and sees, so Jack,
    /// the drawer and the guides name the same corner the same way (owner, 15 Oct 2026). Worked out again on every
    /// load, never saved.
    #[serde(skip)]
    pub official: Option<i32>,

    /// Belongs with the next corner (chicane, S-bend): for the naming.
    pub grouped_with_next: bool,

    /// The place in the chicane (1 = first) and how many parts it has; 0 when it is in none.
    #[serde(skip)]
    pub group_part: i32,
    #[serde(skip)]
    pub group_size: i32,
}

impl TrackTurn {
    /// What the driver hears and sees: the circuit's own number when it is known, else the map's.
    pub fn label(&self) -> i32 {
        self.official.unwrap_or(self.number)
    }

    pub fn flat(&self) -> bool {
        !self.braked && !self.lifted && !self.linked
    }
}

/// The corners of a track, found from the shape of the driven line.
///
/// The old recognition counted "brake points": the n-th time you braked and steered. If you once did not brake for a
/// corner, the numbering of every corner after it shifted, and fast corners without braking did not exist. The number
/// the coach named matched nothing you could count yourself.
///
/// Here a corner comes from the geometry: where the car's heading turns noticeably (curvature above 1/300 m, at least
/// 12° together), it is a corner. That does not depend on how you drive, so the numbering is the same every lap and
/// every session. Turn 1 is the first corner after the start/finish line, and that fits fairly well with how track
/// maps count - a kink of a few degrees does not count, a fast corner taken flat does.
///
/// The map is built once per track and kept; after that the numbering no longer changes, not with another car either.
///
/// Saved with the C# property names (`Version`, `TrackLength`, `Turns`, `Provisional`).
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
pub struct TrackCornerMap {
    pub version: i32,
    pub track_length: f32,
    pub turns: Vec<TrackTurn>,
    /// Built on a lap we want to replace by a better one later.
    pub provisional: bool,
}

impl Default for TrackCornerMap {
    fn default() -> Self {
        Self { version: Self::CURRENT_VERSION, track_length: 0.0, turns: Vec::new(), provisional: false }
    }
}

// Thresholds for the recognition, measured on recordings of Spa, Monza, Cascais, Barcelona and the Nürburgring. A
// corner is a stretch where the heading turns with a radius under 450 m. Sharp (radius under 300 m): from 12°. A long
// fast corner sometimes just misses that sharpness, depending on the line; it counts when it turns at least 25°
// together - otherwise it appears and disappears between two laps.
const CURVATURE_SHARP: f32 = 1.0 / 300.0;
const CURVATURE_ON: f32 = 1.0 / 450.0;
const CURVATURE_OFF: f32 = 1.0 / 700.0;
const MIN_ANGLE_SHARP_DEG: f32 = 12.0;
const MIN_ANGLE_WIDE_DEG: f32 = 25.0;
const HEADING_HALF_WINDOW: i32 = 3; // ±6 m for the heading
const CURVATURE_HALF_WINDOW: i32 = 5; // ±10 m for the curvature
const SMOOTH_HALF_WINDOW: i32 = 3; // ±6 m of smoothing

/// The middle of a name may lie this far (m) outside the corner: the lists are not to the metre.
const NAME_REACH: f32 = 60.0;

fn wrap(i: i32, n: i32) -> usize {
    (((i % n) + n) % n) as usize
}

fn numbered_name() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"(?i)^\s*(turn|t|bocht)\s*\d+\s*$").expect("a fixed pattern"))
}

impl TrackCornerMap {
    pub const CURRENT_VERSION: i32 = 2;

    pub fn turn_by_number(&self, number: i32) -> Option<&TrackTurn> {
        self.turns.iter().find(|t| t.number == number)
    }

    /// Where the turn of this number is in [`turns`](Self::turns).
    pub fn index_of_number(&self, number: i32) -> Option<usize> {
        self.turns.iter().position(|t| t.number == number)
    }

    /// The corners as the map draws them: one per number the driver hears (a chicane's parts can share the circuit's
    /// number), from the first part's turn-in through its apex to the last part's exit, in order along the lap. The
    /// Jack tab and the website draw the same list (the app sends it with the session's corner work).
    pub fn drawn_corners(&self) -> Vec<DrawnCorner> {
        let mut labels: Vec<i32> = Vec::new();
        for t in &self.turns {
            if !labels.contains(&t.label()) {
                labels.push(t.label());
            }
        }
        let mut drawn: Vec<DrawnCorner> = labels
            .into_iter()
            .map(|label| {
                let group: Vec<&TrackTurn> = self.turns.iter().filter(|t| t.label() == label).collect();
                let mut first = group[0];
                for t in &group[1..] {
                    if t.apex < first.apex {
                        first = t;
                    }
                }
                let mut start = group.iter().map(|t| t.start).fold(f32::INFINITY, f32::min);
                let mut end = group.iter().map(|t| t.end).fold(f32::NEG_INFINITY, f32::max);
                if !(end > start) {
                    start = first.apex;
                    end = first.apex;
                }
                DrawnCorner { label, name: first.name.clone().unwrap_or_default(), start, apex: first.apex, end }
            })
            .collect();
        drawn.sort_by(|a, b| a.apex.partial_cmp(&b.apex).unwrap_or(std::cmp::Ordering::Equal));
        drawn
    }

    /// Gives every turn the circuit's own number from the track guide (or clears it when there is none to trust), see
    /// [`TrackTurn::official`]. Returns how many turns got one.
    pub fn apply_official_numbers(&mut self, track: &str, variation: &str) -> usize {
        let official = TrackGuides::official_numbers(track, variation, &self.turns, self.track_length);
        for t in &mut self.turns {
            t.official = official.get(&t.number).copied();
        }
        official.len()
    }

    /// The index of the turn before this one, round the lap.
    pub fn previous_index(&self, index: usize) -> usize {
        (index + self.turns.len() - 1) % self.turns.len()
    }

    /// The index of the turn after this one, round the lap.
    pub fn next_index(&self, index: usize) -> usize {
        (index + 1) % self.turns.len()
    }

    /// The end of the stretch of the turn at this index: the start of that of the next corner.
    pub fn segment_end(&self, index: usize) -> f32 {
        self.turns[self.next_index(index)].segment_start
    }

    /// The distance from a to b forward along the track, 0..length.
    pub fn forward(&self, a: f32, b: f32) -> f32 {
        let d = (b - a) % self.track_length;
        if d < 0.0 {
            d + self.track_length
        } else {
            d
        }
    }

    /// The shortest difference b - a round the loop, -length/2..length/2.
    pub fn delta(&self, a: f32, b: f32) -> f32 {
        let d = self.forward(a, b);
        if d > self.track_length / 2.0 {
            d - self.track_length
        } else {
            d
        }
    }

    /// Builds the map from one whole lap (a window of one track length from u = k·length). `None` when the lap has no
    /// positions or is not a round.
    pub fn build<W: TraceView>(lap: &W, track_length: f32) -> Option<TrackCornerMap> {
        let n = (track_length / TRACE_STEP).floor() as i32;
        if n < 100 || (lap.count() as i64) < n as i64 || !lap.has_positions() {
            return None;
        }
        let count = n as usize;

        // A lap in which the car nearly stood still (spin, collision) gives fake corners.
        if !Self::is_clean_reference_lap(lap, count) {
            return None;
        }

        let (xs, zs, speed) = (lap.x(), lap.z(), lap.speed());

        // The driven line has to be about as long as the track, otherwise it is no lap.
        let mut path_length = 0.0f32;
        for i in 1..count {
            path_length += (sq(xs[i] - xs[i - 1]) + sq(zs[i] - zs[i - 1])).sqrt();
        }
        if path_length < track_length * 0.85 || path_length > track_length * 1.15 {
            return None;
        }

        let w = |i: i32| wrap(i, n);

        let mut heading = vec![0.0f32; count];
        for i in 0..n {
            let (a, b) = (w(i - HEADING_HALF_WINDOW), w(i + HEADING_HALF_WINDOW));
            heading[i as usize] = (zs[b] - zs[a]).atan2(xs[b] - xs[a]);
        }

        let mut raw = vec![0.0f32; count];
        for i in 0..n {
            let dh = wrap_angle(heading[w(i + CURVATURE_HALF_WINDOW)] - heading[w(i - CURVATURE_HALF_WINDOW)]);
            raw[i as usize] = dh / ((2 * CURVATURE_HALF_WINDOW) as f32 * TRACE_STEP);
        }

        let mut k = vec![0.0f32; count];
        for i in 0..n {
            let mut sum = 0.0f32;
            for j in -SMOOTH_HALF_WINDOW..=SMOOTH_HALF_WINDOW {
                sum += raw[w(i + j)];
            }
            k[i as usize] = sum / (2 * SMOOTH_HALF_WINDOW + 1) as f32;
        }

        // Start looking on a straight, so no corner falls across the starting point.
        let mut s0 = 0i32;
        for i in 0..n {
            let mut straight = true;
            let mut j = 0;
            while j < 10 && straight {
                straight = k[w(i + j)].abs() < CURVATURE_OFF;
                j += 1;
            }
            if straight {
                s0 = i;
                break;
            }
        }

        let same = |value: f32, left: bool, off: f32| value.abs() > off && (value > 0.0) == left;
        // (start, end, left, angle in degrees), start and end as grid points round the lap
        let scan = |on: f32, off: f32, min_angle: f32| -> Vec<(i32, i32, bool, f32)> {
            let mut list = Vec::new();
            let mut scanned = 0i32;
            while scanned < n {
                let i = w(s0 + scanned);
                if k[i].abs() <= on {
                    scanned += 1;
                    continue;
                }

                let left = k[i] > 0.0;
                let (mut s, mut e) = (scanned, scanned);
                while s > 0 && same(k[w(s0 + s - 1)], left, off) {
                    s -= 1;
                }
                while e + 1 < n && same(k[w(s0 + e + 1)], left, off) {
                    e += 1;
                }

                let mut angle = 0.0f32;
                for j in s..=e {
                    angle += k[w(s0 + j)] * TRACE_STEP;
                }
                let angle_deg = angle.abs() * 180.0 / PI;
                if angle_deg >= min_angle {
                    list.push((w(s0 + s) as i32, w(s0 + e) as i32, left, angle_deg));
                }
                scanned = e + 1;
            }
            list
        };

        // On the loop: does one of the points of the one stretch lie in the other?
        let inside = |x: i32, s: i32, e: i32| w(x - s) <= w(e - s);
        let overlap = |s1: i32, e1: i32, s2: i32, e2: i32| {
            inside(s2, s1, e1) || inside(e2, s1, e1) || inside(s1, s2, e2) || inside(e1, s2, e2)
        };

        // Two rounds of looking. First the sharp corners (radius under 300 m, and apart as soon as it drops under
        // 450 m: so two corners the same way with a short straight between them stay two corners). Then the long fast
        // corners (radius under 450 m, 25° or more together) in places where no sharp corner lies yet.
        let mut found = scan(CURVATURE_SHARP, CURVATURE_ON, MIN_ANGLE_SHARP_DEG);
        for wide in scan(CURVATURE_ON, CURVATURE_OFF, MIN_ANGLE_WIDE_DEG) {
            if !found.iter().any(|f| overlap(f.0, f.1, wide.0, wide.1)) {
                found.push(wide);
            }
        }

        if found.len() < 2 {
            return None;
        }

        let mut map = TrackCornerMap { track_length, ..Default::default() };
        for (s, e, left, angle) in found {
            let len = w(e - s) as i32 + 1;
            let entry_speed = speed[s as usize];
            let mut min_idx = s as usize;
            let mut max_k_idx = s as usize;
            for j in 0..len {
                let idx = w(s + j);
                if speed[idx] < speed[min_idx] {
                    min_idx = idx;
                }
                if k[idx].abs() > k[max_k_idx].abs() {
                    max_k_idx = idx;
                }
            }

            // The top of the corner: where you go slowest, but only when you really lose speed. In a flat-out corner
            // the lowest speed says nothing; there it is the point where the corner is sharpest.
            let slows_down = entry_speed > 0.0 && (entry_speed - speed[min_idx]) / entry_speed >= 0.04;
            let apex = if slows_down { min_idx } else { max_k_idx };

            let min_kph = speed[min_idx] * 3.6;
            map.turns.push(TrackTurn {
                start: s as f32 * TRACE_STEP,
                end: e as f32 * TRACE_STEP,
                apex: apex as f32 * TRACE_STEP,
                left,
                angle_deg: angle,
                min_speed_kph: min_kph,
                kind: if min_kph < 80.0 && angle >= 100.0 {
                    TurnKind::Hairpin
                } else if min_kph < 110.0 {
                    TurnKind::Slow
                } else if min_kph < 170.0 {
                    TurnKind::Medium
                } else {
                    TurnKind::Fast
                },
                ..Default::default()
            });
        }

        // Turn 1 is the first after the line.
        map.turns.sort_by(|a, b| a.apex.partial_cmp(&b.apex).unwrap_or(std::cmp::Ordering::Equal));
        for (i, t) in map.turns.iter_mut().enumerate() {
            t.number = i as i32 + 1;
        }

        map.place_segments(lap);
        map.mark_groups();
        Some(map)
    }

    /// Nowhere under 20 km/h (after the first metres) and no pits or invalid.
    pub fn is_clean_reference_lap<W: TraceView>(lap: &W, n: usize) -> bool {
        Self::why_not_clean(lap, n, false).is_none()
    }

    /// Why a lap cannot be the reference for the map (for the log), or `None` when it can. The invalid flag of the
    /// first metres is not this lap's: a trace point takes the flags of the nearer frame, so the verdict on the lap
    /// before reaches up to half a frame past the line (3.5 m at 10 Hz and 250 km/h). Every lap after an invalid one
    /// was refused for it (the AC EVO weekend of 22 October: "invalid from 0 m" on clean laps). With `allow_invalid` a
    /// lap the game called invalid (track limits) still counts: its corners are where they are.
    pub fn why_not_clean<W: TraceView>(lap: &W, n: usize, allow_invalid: bool) -> Option<String> {
        const CARRIED_OVER: usize = 5; // points, 10 m
        let (flags, speed) = (lap.flags(), lap.speed());
        for i in 0..n.min(lap.count()) {
            let at = || fixed((i as f32 * TRACE_STEP) as f64, 0);
            if flags[i] & trace_flags::IN_PIT != 0 {
                return Some(format!("in the pits at {} m", at()));
            }
            if !allow_invalid && i >= CARRIED_OVER && flags[i] & trace_flags::INVALIDATED != 0 {
                return Some(format!("invalid from {} m", at()));
            }
            if i > 25 && speed[i] < 20.0 / 3.6 {
                return Some(format!("below 20 km/h at {} m", at()));
            }
        }
        None
    }

    /// Fixes per corner where its stretch of time begins, from how the reference lap gets there: braking, a lift, or
    /// flat out.
    fn place_segments<W: TraceView>(&mut self, lap: &W) {
        let n = (self.track_length / TRACE_STEP).floor() as i32;
        let w = |i: i32| wrap(i, n);
        let idx = |d: f32| w((d / TRACE_STEP).round_ties_even() as i32) as i32;
        let (brakes, throttles) = (lap.brake(), lap.throttle());
        let sustained = |i: i32| {
            let mut sum = 0.0f32;
            for j in 0..4 {
                sum += brakes[w(i + j)];
            }
            sum / 4.0 >= 0.10
        };

        let count = self.turns.len();
        for t in 0..count {
            let prev = &self.turns[(t + count - 1) % count];
            let (prev_end, prev_apex) = (prev.end, prev.apex);
            let (turn_start, turn_apex, turn_end) = (self.turns[t].start, self.turns[t].apex, self.turns[t].end);

            let from = idx(prev_end);
            let span = w(idx(turn_end) - from) as i32;

            // A new brake point: the brake must have been off first. Braking that carries on out of the corner before
            // is no brake point for this one.
            let mut brake: Option<i32> = None;
            let mut released = brakes[from as usize] < 0.05;
            let mut j = 0;
            while j <= span && brake.is_none() {
                let i = w(from + j) as i32;
                j += 1;
                if !released {
                    released = brakes[i as usize] < 0.05;
                    continue;
                }
                if brakes[i as usize] >= 0.10 && sustained(i) {
                    brake = Some(i);
                }
            }

            // A lift only counts when you were at (nearly) full throttle first.
            let mut lift_from = w(idx(turn_start) - 50) as i32;
            if w(lift_from - from) as i32 > span {
                lift_from = from;
            }
            let lift_span = w(idx(turn_apex) - lift_from) as i32;
            let mut lift: Option<i32> = None;
            let mut saw_full = false;
            let mut min_throttle = 1.0f32;
            for j in 0..=lift_span {
                let i = w(lift_from + j);
                min_throttle = min_throttle.min(throttles[i]);
                if throttles[i] >= 0.90 {
                    saw_full = true;
                } else if saw_full && lift.is_none() && throttles[i] < 0.85 {
                    lift = Some(i as i32);
                }
            }

            let mut entry = match (brake, lift) {
                (Some(b), _) => b as f32 * TRACE_STEP - 50.0,
                (None, Some(l)) => l as f32 * TRACE_STEP - 25.0,
                (None, None) => turn_start - 20.0,
            };

            // Not before the top of the corner before: that one has its own stretch.
            let min_start = prev_apex + 4.0;
            if self.delta(min_start, entry) < 0.0 {
                entry = min_start;
            }
            let segment_start = self.normalize(entry);

            let turn = &mut self.turns[t];
            turn.braked = brake.is_some();
            turn.lifted = brake.is_none() && lift.is_some();
            turn.linked = brake.is_none() && lift.is_none() && min_throttle < 0.60;
            turn.segment_start = segment_start;
        }
    }

    /// Chicanes and corner combinations: corners that follow each other directly, the other way, without a brake
    /// point of its own for the second. Only when it is slow enough - Eau Rouge is no chicane.
    fn mark_groups(&mut self) {
        for t in 0..self.turns.len().saturating_sub(1) {
            let (a, b) = (&self.turns[t], &self.turns[t + 1]);
            let gap = self.forward(a.end, b.start);
            let grouped =
                gap < 60.0 && a.left != b.left && !b.braked && (a.braked || a.linked || a.min_speed_kph < 160.0);
            self.turns[t].grouped_with_next = grouped;
        }
        self.assign_group_parts();
    }

    /// After loading from JSON (the parts are not in there) or after the grouping.
    pub fn assign_group_parts(&mut self) {
        for t in &mut self.turns {
            t.group_part = 0;
            t.group_size = 0;
        }
        let count = self.turns.len();
        for t in 0..count {
            if !self.turns[t].grouped_with_next || (t > 0 && self.turns[t - 1].grouped_with_next) {
                continue;
            }
            let mut end = t;
            while end + 1 < count && self.turns[end].grouped_with_next {
                end += 1;
            }
            for k in t..=end {
                self.turns[k].group_part = (k - t + 1) as i32;
                self.turns[k].group_size = (end - t + 1) as i32;
            }
        }
    }

    /// Forgets every corner name, so they can be found again.
    pub fn clear_names(&mut self) {
        for t in &mut self.turns {
            t.name = None;
        }
    }

    /// Puts real corner names from the server on the map (name + start/end in metres).
    ///
    /// Those distances belong to a certain version of the track and a certain start/finish line; they often do not
    /// match what the game measures. So only when most of the names fall on a corner - otherwise rather no names than
    /// wrong ones. "Turn 9" and the like are skipped: that is no name, and the number clashes with our own count.
    ///
    /// `exact`: the names lie on this game's own distances (placed by hand): do not shift them.
    pub fn apply_names(&mut self, names: &[(String, f32, f32)], exact: bool) -> usize {
        let real: Vec<&(String, f32, f32)> =
            names.iter().filter(|n| !n.0.trim().is_empty() && !numbered_name().is_match(&n.0)).collect();
        if real.is_empty() || self.turns.is_empty() {
            return 0;
        }

        // A list for a longer layout of the same circuit does not fit this one: its names would wrap round the lap
        // onto the wrong corners (Speedland's kart layout of 989 m, 9 October: a list up to 1190 m put "Final Turn" on
        // turn 3 and "Gravel Section" on turn 9). No name is better than a wrong one.
        if !exact && self.track_length > 0.0 && real.iter().any(|n| n.2 > self.track_length * 1.05) {
            return 0;
        }

        let total = |m: &[(usize, &str, f32)]| m.iter().map(|x| x.2 as f64).sum::<f64>() as f32;
        let mut best_matches = self.match_names(&real, 0.0);
        let mut fits = exact || best_matches.len() as f64 >= (real.len() as f64 * 0.6).ceil();

        // The list can count from another start/finish line than the game (AMS2 Spa lies 709 m further than the
        // server's list: nothing fitted there, so Fred and Jack never said "La Source"). Then look for the shift at
        // which the most names fall on a corner. Strict: a short list fits a wrong shift often enough too (Brands
        // Hatch: Paddock Hill Bend on the GP loop), and a wrong name is worse than no name.
        if !fits && real.len() >= 6 {
            let mut offset = 5.0f32;
            // A step of five metres round any real track; the bound only stops a length that is no number
            for _ in 0..200_000 {
                if !(offset < self.track_length) {
                    break;
                }
                let m = self.match_names(&real, offset);
                if m.len() > best_matches.len()
                    || m.len() == best_matches.len() && total(&m) < total(&best_matches) - 1.0
                {
                    best_matches = m;
                }
                offset += 5.0;
            }
            let average = if best_matches.is_empty() {
                f32::NAN
            } else {
                (best_matches.iter().map(|x| x.2 as f64).sum::<f64>() / best_matches.len() as f64) as f32
            };
            fits = best_matches.len() as f64 >= (real.len() as f64 * 0.75).ceil() && average <= 25.0;
        }
        if !fits || best_matches.is_empty() {
            return 0;
        }

        // One name per corner: when more than one falls on the same corner, the nearest.
        let mut applied = 0;
        let mut seen: Vec<usize> = Vec::new();
        for m in &best_matches {
            if seen.contains(&m.0) {
                continue;
            }
            seen.push(m.0);
            let mut pick = m;
            for other in best_matches.iter().filter(|x| x.0 == m.0) {
                if other.2 < pick.2 {
                    pick = other;
                }
            }
            if self.turns[pick.0].name.is_none() {
                self.turns[pick.0].name = Some(pick.1.to_string());
                applied += 1;
            }
        }
        applied
    }

    /// Per name the turn (its index) it falls on or nearest to, within reach: (turn, name, distance).
    fn match_names<'a>(&self, names: &[&'a (String, f32, f32)], offset: f32) -> Vec<(usize, &'a str, f32)> {
        let mut matches = Vec::new();
        for n in names {
            let mid = self.normalize((n.1 + n.2) / 2.0 + offset);
            let mut best: Option<usize> = None;
            let mut best_dist = f32::MAX;
            for (i, t) in self.turns.iter().enumerate() {
                // Inside the corner counts as a hit; otherwise the distance to the nearest end.
                let (into, span) = (self.forward(t.start, mid), self.forward(t.start, t.end));
                let dist = if into <= span { 0.0 } else { self.forward(t.end, mid).min(self.forward(mid, t.start)) };
                if dist < best_dist {
                    best_dist = dist;
                    best = Some(i);
                }
            }
            if let Some(best) = best {
                if best_dist <= NAME_REACH {
                    matches.push((best, n.0.as_str(), best_dist));
                }
            }
        }
        matches
    }

    pub fn normalize(&self, d: f32) -> f32 {
        let r = d % self.track_length;
        if r < 0.0 {
            r + self.track_length
        } else {
            r
        }
    }

    pub fn to_json(&self) -> String {
        // System.Text.Json writes a whole float as "200", not "200.0" (crate::dotnet::json)
        crate::dotnet::json::to_json(self).unwrap_or_default()
    }

    pub fn from_json(json: &str) -> Option<TrackCornerMap> {
        let mut map: TrackCornerMap = serde_json::from_str(json).ok()?;
        if map.version != Self::CURRENT_VERSION || map.turns.len() < 2 {
            return None;
        }
        map.assign_group_parts();
        Some(map)
    }
}

fn wrap_angle(mut a: f32) -> f32 {
    // An angle between two headings is within two turns; the bound only stops a NaN or an infinity
    for _ in 0..8 {
        if a > PI {
            a -= 2.0 * PI;
        } else if a < -PI {
            a += 2.0 * PI;
        } else {
            break;
        }
    }
    a
}

fn sq(v: f32) -> f32 {
    v * v
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;
    use crate::coaching::shared::testing::Window;

    /// A lap on the 2 m grid, made of pieces of (length in metres, radius; 0 = straight, positive = to the left as
    /// the map sees it). `speed_of(piece, share of the piece)` gives the speed (m/s), the throttle and the brake.
    pub(crate) fn drive(pieces: &[(f32, f32)], speed_of: impl Fn(usize, f32) -> (f32, f32, f32)) -> (Window, f32) {
        let length: f32 = pieces.iter().map(|p| p.0).sum();
        let n = (length / TRACE_STEP).floor() as usize;
        let mut w = Window::new(0.0, n + 1);
        let (mut x, mut z, mut heading) = (0.0f64, 0.0f64, 0.0f64);
        let (mut piece, mut into, mut time) = (0usize, 0.0f32, 0.0f32);
        for i in 0..=n {
            while piece + 1 < pieces.len() && into >= pieces[piece].0 {
                into -= pieces[piece].0;
                piece += 1;
            }
            let len = pieces[piece].0;
            let (speed, throttle, brake) = speed_of(piece, (into / len).clamp(0.0, 1.0));
            w.x[i] = x as f32;
            w.z[i] = z as f32;
            w.speed[i] = speed;
            w.throttle[i] = throttle;
            w.brake[i] = brake;
            w.time[i] = time;
            time += TRACE_STEP / speed.max(1.0);
            // Two metres further along the line, through the end of a piece when one lies within them
            let (mut left, mut at, mut within) = (TRACE_STEP as f64, piece, into as f64);
            for _ in 0..8 {
                let (len, radius) = (pieces[at].0 as f64, pieces[at].1 as f64);
                let part = if at + 1 < pieces.len() { left.min((len - within).max(0.0)) } else { left };
                let turn = if radius != 0.0 { part / radius } else { 0.0 };
                heading += turn / 2.0;
                x += heading.cos() * part;
                z += heading.sin() * part;
                heading += turn / 2.0;
                left -= part;
                if left <= 1e-9 {
                    break;
                }
                at += 1;
                within = 0.0;
            }
            into += TRACE_STEP;
        }
        (w, length)
    }

    /// Four corners of 90° to the left with radius 50 m (78.54 m each) and four straights, the line halfway the first
    /// straight: corners 1 and 3 braked for (from 60 m and from 917 m), corner 2 lifted for (from 548.5 m), corner 4
    /// flat.
    pub(crate) fn square() -> (Window, f32) {
        let arc = 50.0 * PI / 2.0;
        let pieces = [
            (150.0, 0.0),
            (arc, 50.0),
            (400.0, 0.0),
            (arc, 50.0),
            (300.0, 0.0),
            (arc, 50.0),
            (400.0, 0.0),
            (arc, 50.0),
            (150.0, 0.0),
        ];
        drive(&pieces, |piece, share| match piece {
            0 if share >= 0.4 => (60.0 - 50.0 * (share - 0.4), 0.0, 0.8),
            1 | 5 => (30.0, 0.5, 0.0),
            // The straight before corner 2: a lift over the last fifth
            2 if share >= 0.8 => (55.0, 0.5, 0.0),
            3 => (55.0, 0.7, 0.0),
            4 if share >= 0.7 => (60.0 - 100.0 * (share - 0.7), 0.0, 0.8),
            _ => (60.0, 1.0, 0.0),
        })
    }

    #[test]
    fn the_corners_come_from_the_shape_of_the_driven_line() {
        let (lap, length) = square();
        let map = TrackCornerMap::build(&lap, length).expect("a map");
        assert_eq!(map.turns.len(), 4, "{:?}", map.turns);
        assert_eq!(map.turns.iter().map(|t| t.number).collect::<Vec<_>>(), [1, 2, 3, 4]);
        for t in &map.turns {
            assert!(t.left, "all to the same side");
            assert!((t.angle_deg - 90.0).abs() < 8.0, "T{}: {}", t.number, t.angle_deg);
        }
        let t = &map.turns;
        // Where they lie (the smoothing of the line makes a corner a few metres longer at both ends)
        assert!((t[0].start - 150.0).abs() < 16.0 && (t[0].end - 228.5).abs() < 16.0, "{:?}", t[0]);
        assert!((t[1].start - 628.5).abs() < 16.0 && (t[2].start - 1007.1).abs() < 16.0 && (t[3].start - 1485.6).abs() < 16.0);
        assert!(t.iter().all(|t| t.start < t.apex && t.apex < t.end));
        // How fast they are, and how the lap gets there
        assert_eq!(t.iter().map(|t| t.kind).collect::<Vec<_>>(), [TurnKind::Slow, TurnKind::Fast, TurnKind::Slow, TurnKind::Fast]);
        assert!((t[0].min_speed_kph - 108.0).abs() < 0.01 && (t[3].min_speed_kph - 216.0).abs() < 0.01);
        assert_eq!(t.iter().map(|t| (t.braked, t.lifted, t.linked)).collect::<Vec<_>>(), [
            (true, false, false),
            (false, true, false),
            (true, false, false),
            (false, false, false),
        ]);
        assert!(t[3].flat() && !t[0].flat());
        // The stretch of a braked corner starts 50 m before its brake point, of a lifted one 25 m before the lift, of a
        // flat one 20 m before the corner
        assert!((t[0].segment_start - 10.0).abs() <= 4.0, "{}", t[0].segment_start);
        assert!((t[1].segment_start - 524.5).abs() <= 4.0, "{}", t[1].segment_start);
        assert!((t[2].segment_start - 867.5).abs() <= 4.0, "{}", t[2].segment_start);
        assert!((t[3].segment_start - (t[3].start - 20.0)).abs() < 0.01);
        assert_eq!(map.segment_end(0), t[1].segment_start);
        assert_eq!(map.segment_end(3), t[0].segment_start);
        // No chicanes: the corners all turn the same way and lie far apart
        assert!(t.iter().all(|t| !t.grouped_with_next && t.group_part == 0));
        assert_eq!((map.version, map.provisional), (2, false));
    }

    #[test]
    fn a_lap_that_cannot_be_the_reference_gives_no_map() {
        let (lap, length) = square();
        assert!(TrackCornerMap::why_not_clean(&lap, lap.count(), false).is_none());
        // No positions
        let mut blind = lap.clone();
        blind.x.iter_mut().for_each(|x| *x = 0.0);
        blind.z.iter_mut().for_each(|z| *z = 0.0);
        assert!(TrackCornerMap::build(&blind, length).is_none());
        // The pits, a stop, and a lap the game took away
        let mut pits = lap.clone();
        pits.flags[100] = trace_flags::IN_PIT;
        assert_eq!(TrackCornerMap::why_not_clean(&pits, pits.count(), false).as_deref(), Some("in the pits at 200 m"));
        assert!(TrackCornerMap::build(&pits, length).is_none());
        let mut spun = lap.clone();
        spun.speed[400] = 3.0;
        assert_eq!(TrackCornerMap::why_not_clean(&spun, spun.count(), false).as_deref(), Some("below 20 km/h at 800 m"));
        spun.speed[400] = 60.0;
        spun.speed[20] = 3.0; // the first metres off the grid do not count
        assert!(TrackCornerMap::is_clean_reference_lap(&spun, spun.count()));
        let mut invalid = lap.clone();
        invalid.flags[..5].iter_mut().for_each(|f| *f = trace_flags::INVALIDATED);
        assert!(TrackCornerMap::is_clean_reference_lap(&invalid, invalid.count()), "carried over from the lap before");
        invalid.flags[5] = trace_flags::INVALIDATED;
        assert_eq!(TrackCornerMap::why_not_clean(&invalid, invalid.count(), false).as_deref(), Some("invalid from 10 m"));
        assert!(TrackCornerMap::why_not_clean(&invalid, invalid.count(), true).is_none());
        // Too short a track, a window that does not hold the lap, a line that is not as long as the track
        assert!(TrackCornerMap::build(&lap, 150.0).is_none());
        assert!(TrackCornerMap::build(&lap, length * 2.0).is_none());
        let mut small = lap.clone();
        small.x.iter_mut().for_each(|x| *x *= 0.5);
        small.z.iter_mut().for_each(|z| *z *= 0.5);
        assert!(TrackCornerMap::build(&small, length).is_none());
    }

    #[test]
    fn a_quick_left_right_without_a_brake_point_of_its_own_is_one_chicane() {
        // A straight with a chicane in it (60° left at radius 40, 20 m, 60° right), a hairpin, the straight back and a
        // second, wider hairpin that brings the line back to where it began
        let arc = 40.0 * PI / 3.0;
        let (across, sideways) = (2.0 * 40.0 * 0.866_025_4 + 10.0, 2.0 * 20.0 + 17.320_508);
        let wide = 50.0 + sideways / 2.0;
        let pieces = [
            (400.0, 0.0),
            (arc, 40.0),
            (20.0, 0.0),
            (arc, -40.0),
            (600.0, 0.0),
            (50.0 * PI, 50.0),
            (1300.0 + across, 0.0),
            (wide * PI, wide),
            (300.0, 0.0),
        ];
        let (lap, length) = drive(&pieces, |piece, share| match piece {
            0 => if share < 0.7 { (60.0, 1.0, 0.0) } else { (60.0 - 110.0 * (share - 0.7), 0.0, 0.8) },
            1..=3 => (27.0, 0.4, 0.0),
            4 | 6 => if share < 0.8 { (60.0, 1.0, 0.0) } else { (40.0, 0.0, 0.7) },
            5 | 7 => (20.0, 0.5, 0.0),
            _ => (50.0, 1.0, 0.0),
        });
        let map = TrackCornerMap::build(&lap, length).expect("a map");
        assert_eq!(map.turns.len(), 4, "{:?}", map.turns);
        let t = &map.turns;
        assert!(t[0].left && !t[1].left && t[0].braked && !t[1].braked);
        assert!(t[0].grouped_with_next && !t[1].grouped_with_next);
        assert_eq!((t[0].group_part, t[0].group_size, t[1].group_part, t[1].group_size), (1, 2, 2, 2));
        assert_eq!((t[2].group_part, t[2].kind, t[3].kind), (0, TurnKind::Hairpin, TurnKind::Hairpin));
        assert!((t[2].angle_deg - 180.0).abs() < 10.0);
        // The second part's stretch starts no earlier than just past the first part's apex
        assert!(map.delta(t[0].apex + 4.0, t[1].segment_start) >= 0.0);
    }

    fn turn(number: i32, start: f32, end: f32) -> TrackTurn {
        TrackTurn { number, start, end, apex: (start + end) / 2.0, ..Default::default() }
    }

    fn names(list: &[(&str, f32, f32)]) -> Vec<(String, f32, f32)> {
        list.iter().map(|n| (n.0.to_string(), n.1, n.2)).collect()
    }

    #[test]
    fn distances_round_the_loop() {
        let map = TrackCornerMap { track_length: 4000.0, ..Default::default() };
        assert_eq!(map.forward(3900.0, 100.0), 200.0);
        assert_eq!(map.forward(100.0, 3900.0), 3800.0);
        assert_eq!(map.delta(100.0, 3900.0), -200.0);
        assert_eq!(map.delta(100.0, 300.0), 200.0);
        assert_eq!(map.normalize(-50.0), 3950.0);
        assert_eq!(map.normalize(4100.0), 100.0);
    }

    #[test]
    fn names_are_put_on_the_corners_they_fall_on() {
        let mut map = TrackCornerMap {
            track_length: 4000.0,
            turns: vec![turn(1, 300.0, 400.0), turn(2, 1000.0, 1100.0), turn(3, 2000.0, 2100.0), turn(4, 3000.0, 3100.0)],
            ..Default::default()
        };
        let list = names(&[("First", 320.0, 380.0), ("Turn 2", 1000.0, 1100.0), ("t 3", 2000.0, 2100.0), ("Bocht 4", 3000.0, 3100.0), ("Last", 3120.0, 3180.0), (" ", 0.0, 1.0)]);
        assert_eq!(map.apply_names(&list, false), 2, "numbered entries are no names");
        assert_eq!(map.turns.iter().map(|t| t.name.as_deref()).collect::<Vec<_>>(), [Some("First"), None, None, Some("Last")]);
        // A name that is there stays; two names on one corner: the nearest
        map.clear_names();
        let two = names(&[("Near", 3090.0, 3110.0), ("Nearer", 3040.0, 3060.0), ("Far", 3140.0, 3160.0)]);
        assert_eq!(map.apply_names(&two, false), 1);
        assert_eq!(map.turns[3].name.as_deref(), Some("Near"), "the first of two that both lie in the corner");
        // Too few fall on a corner: rather no names than wrong ones
        map.clear_names();
        let off = names(&[("A", 600.0, 700.0), ("B", 1500.0, 1600.0), ("C", 2040.0, 2060.0)]);
        assert_eq!(map.apply_names(&off, false), 0);
        assert_eq!(map.apply_names(&off, true), 1, "placed by hand: applied as they are");
        // A list for a longer layout does not fit
        map.clear_names();
        assert_eq!(map.apply_names(&names(&[("First", 320.0, 380.0), ("Beyond", 4300.0, 4400.0)]), false), 0);
        assert_eq!(map.apply_names(&[], false), 0);
    }

    #[test]
    fn a_list_from_another_start_line_is_shifted_to_fit() {
        let starts = [300.0, 1000.0, 1500.0, 2000.0, 2600.0, 3000.0, 3500.0];
        let mut map = TrackCornerMap {
            track_length: 4000.0,
            turns: starts.iter().enumerate().map(|(i, &s)| turn(i as i32 + 1, s, s + 100.0)).collect(),
            ..Default::default()
        };
        // The list counts from a line 705 m before the game's
        let list: Vec<(String, f32, f32)> = starts
            .iter()
            .enumerate()
            .map(|(i, &s)| (format!("Corner {}", (b'A' + i as u8) as char), (s + 4000.0 - 705.0) % 4000.0 + 20.0, (s + 4000.0 - 705.0) % 4000.0 + 80.0))
            .collect();
        assert_eq!(map.apply_names(&list, false), 7);
        assert_eq!(map.turns[0].name.as_deref(), Some("Corner A"));
        assert_eq!(map.turns[6].name.as_deref(), Some("Corner G"));
        // A short list is not shifted
        map.clear_names();
        assert_eq!(map.apply_names(&list[2..], false), 0);
    }

    #[test]
    fn the_map_is_saved_as_the_csharp_app_saves_it() {
        // As the C# writes it (System.Text.Json, the enum by name)
        let saved = r#"{"Version":2,"TrackLength":4000,"Turns":[
            {"Number":1,"Start":300,"End":400,"Apex":350.5,"Left":true,"AngleDeg":90.25,"MinSpeedKph":95,"Kind":"Slow","SegmentStart":180,"Braked":true,"Lifted":false,"Linked":false,"Name":"First","GroupedWithNext":true},
            {"Number":2,"Start":420,"End":500,"Apex":460,"Left":false,"AngleDeg":60,"MinSpeedKph":120,"Kind":2,"SegmentStart":354.5,"Braked":false,"Lifted":false,"Linked":true,"Name":null,"GroupedWithNext":false},
            {"Number":3,"Start":2000,"End":2100,"Apex":2050,"Left":true,"AngleDeg":40,"MinSpeedKph":200,"Kind":"fast","SegmentStart":1980,"Braked":false,"Lifted":false,"Linked":false,"Name":null,"GroupedWithNext":false,"Extra":1}
            ],"Provisional":true}"#;
        let map = TrackCornerMap::from_json(saved).expect("a map");
        assert_eq!((map.version, map.track_length, map.provisional, map.turns.len()), (2, 4000.0, true, 3));
        let t = &map.turns;
        assert_eq!((t[0].number, t[0].apex, t[0].angle_deg, t[0].kind, t[0].name.as_deref()), (1, 350.5, 90.25, TurnKind::Slow, Some("First")));
        assert_eq!((t[1].kind, t[1].linked, t[1].name.as_deref(), t[2].kind), (TurnKind::Medium, true, None, TurnKind::Fast));
        // The parts of the chicane are worked out again, the circuit's number is never saved
        assert_eq!((t[0].group_part, t[0].group_size, t[1].group_part, t[2].group_part), (1, 2, 2, 0));
        assert_eq!((t[0].official, t[0].label()), (None, 1));

        let mut again = map.clone();
        again.turns[0].official = Some(7);
        let text = again.to_json();
        assert!(text.starts_with(r#"{"Version":2,"TrackLength":4000,"Turns":[{"Number":1,"Start":300,"End":400,"Apex":350.5,"Left":true,"AngleDeg":90.25,"MinSpeedKph":95,"Kind":"Slow","SegmentStart":180,"Braked":true,"Lifted":false,"Linked":false,"Name":"First","GroupedWithNext":true}"#), "{text}");
        assert!(text.ends_with(r#""Name":null,"GroupedWithNext":false}],"Provisional":true}"#), "{text}");
        assert!(!text.contains("Official") && !text.contains("GroupPart"));
        assert_eq!(TrackCornerMap::from_json(&text), Some(map));

        // Another version, too few turns, or no JSON: no map
        assert!(TrackCornerMap::from_json(&saved.replace("\"Version\":2", "\"Version\":1")).is_none());
        assert!(TrackCornerMap::from_json(r#"{"Version":2,"TrackLength":4000,"Turns":[{"Number":1}]}"#).is_none());
        assert!(TrackCornerMap::from_json(r#"{"TrackLength":4000,"Turns":[{"Number":1},{"Number":2}]}"#).is_some(), "a map without a version is this version");
        assert!(TrackCornerMap::from_json(r#"{"Version":2,"Turns":[{"Number":"one"},{"Number":2}]}"#).is_none());
        assert!(TrackCornerMap::from_json(r#"{"Version":2,"Turns":[{"Kind":"Bend"},{"Number":2}]}"#).is_none());
        assert!(TrackCornerMap::from_json("not json").is_none());
    }

    #[test]
    fn the_corners_as_the_map_draws_them() {
        let mut map = TrackCornerMap {
            track_length: 4000.0,
            turns: vec![turn(1, 300.0, 400.0), turn(2, 420.0, 500.0), turn(3, 2000.0, 2100.0)],
            ..Default::default()
        };
        map.turns[0].name = Some("Chicane".into());
        // The two parts of the chicane share the circuit's number 1; the third corner is the circuit's 2
        map.turns[0].official = Some(1);
        map.turns[1].official = Some(1);
        map.turns[2].official = Some(2);
        let drawn = map.drawn_corners();
        assert_eq!(drawn, vec![
            DrawnCorner { label: 1, name: "Chicane".into(), start: 300.0, apex: 350.0, end: 500.0 },
            DrawnCorner { label: 2, name: String::new(), start: 2000.0, apex: 2050.0, end: 2100.0 },
        ]);
        assert_eq!(map.turn_by_number(3).map(|t| t.label()), Some(2));
        assert_eq!((map.index_of_number(2), map.index_of_number(9)), (Some(1), None));
        assert_eq!((map.previous_index(0), map.next_index(2)), (2, 0));
    }
}
