//! Port of `Coaching/CombinedLap.cs`.

use std::borrow::Cow;
use std::collections::HashMap;
use std::rc::Rc;
use std::sync::Arc;

use super::session_trace::SessionTrace;
use super::shared::{trace_flags, TraceView};
use super::track_corner_map::TrackCornerMap;

/// One driven lap on a grid of ten metres, from the start line: the clock and the speed on every edge, and where it
/// was in traffic or off the road. What [`CombinedLap`] works with; made from the session's trace (live, or an earlier
/// session played back), so it holds no more than a lap needs to be kept for a whole session and the sessions before
/// it.
#[derive(Debug, Clone, PartialEq)]
pub struct GridLap {
    /// The lap time (s).
    pub time: f32,
    /// Seconds since the line on every edge (edge e lies at e × [`Self::STEP`] metres); NaN where not known.
    pub t: Vec<f32>,
    /// Speed on every edge (m/s); NaN where not known.
    pub v: Vec<f32>,
    /// Per edge, for the ten metres after it: off the track, wide, in the pits, under yellow, or where the game took
    /// the lap away (track limits).
    pub spoiled: Vec<bool>,
    /// Per edge: a car within about a second, or close in front (its tow, its braking).
    pub traffic: Vec<bool>,
    /// A lap whose time counts: not through the pits, not taken away by the game.
    pub valid: bool,
    /// Where the lap comes from ("session", "history:412"): to tell how many sessions a combined lap is made of.
    pub source: String,
    /// The lap of its trace.
    pub lap: i32,
}

impl GridLap {
    pub const STEP: f32 = 10.0;

    /// A lap from its clock and speeds; without `spoiled` or `traffic` nothing was spoiled or in traffic. The C#
    /// defaults: valid, source "session", lap 0.
    #[allow(clippy::too_many_arguments)]
    pub fn new(
        time: f32,
        t: Vec<f32>,
        v: Vec<f32>,
        spoiled: Option<Vec<bool>>,
        traffic: Option<Vec<bool>>,
        valid: bool,
        source: &str,
        lap: i32,
    ) -> Self {
        let size = v.len();
        Self {
            time,
            t,
            v,
            spoiled: spoiled.unwrap_or_else(|| vec![false; size]),
            traffic: traffic.unwrap_or_else(|| vec![false; size]),
            valid,
            source: source.to_string(),
            lap,
        }
    }

    pub fn size(&self) -> usize {
        self.v.len()
    }

    /// Lap `lap` of a session trace, line to line (the C# `GridLap.From`). `None` when the trace does not hold all of
    /// it in one piece, or there is no lap to make of it.
    pub fn from_trace(trace: &SessionTrace, lap: i32, source: &str) -> Option<GridLap> {
        let length = trace.track_length();
        if length < 500.0 {
            return None;
        }
        let u0 = lap as f32 * length;
        let w = trace.try_get_window(u0, u0 + length)?;
        Self::from_window(Some(&w), length, lap, source)
    }

    /// Lap `lap` of a trace, line to line, from the window that holds it: the caller asks the session trace for the
    /// window from `lap × track_length` to one track length further (`SessionTrace.TryGetWindow`) and passes `None`
    /// when the trace does not hold all of it in one piece. `None` when there is no lap to make of it.
    pub fn from_window<W: TraceView>(window: Option<&W>, track_length: f32, lap: i32, source: &str) -> Option<GridLap> {
        let length = track_length;
        if length < 500.0 {
            return None;
        }
        let u0 = lap as f32 * length;
        let w = window?;
        let t0 = w.time_at(u0);
        let time = w.time_at(u0 + length) - t0;
        if !(time > 0.0) {
            return None;
        }
        let n = (length / Self::STEP).floor() as usize + 1;
        let mut t = vec![0.0f32; n];
        let mut v = vec![0.0f32; n];
        let mut spoiled = vec![false; n];
        let mut traffic = vec![false; n];
        let speed = w.speed();
        for e in 0..n {
            let u = u0 + e as f32 * Self::STEP;
            t[e] = w.time_at(u) - t0;
            v[e] = speed[w.index_at(u)];
        }
        const SPOIL: u8 = trace_flags::IN_PIT | trace_flags::OFF_TRACK | trace_flags::WIDE | trace_flags::YELLOW;
        const NEAR: u8 = trace_flags::TRAFFIC | trace_flags::TOW;
        let flags = w.flags();
        let (first, last) = (w.index_at(u0), w.index_at(u0 + length));
        let mut invalid = flags[first] & trace_flags::INVALIDATED != 0;
        for i in first..=last {
            let e = (((w.u_at(i) - u0) / Self::STEP) as i64).clamp(0, n as i64 - 1) as usize;
            let f = flags[i];
            if f & SPOIL != 0 {
                spoiled[e] = true;
            }
            if f & NEAR != 0 {
                traffic[e] = true;
            }
            // Where the game takes the lap away is where the track limits were broken: that stretch is no example.
            // The rest of the lap keeps the flag and was driven like any other.
            let now = f & trace_flags::INVALIDATED != 0;
            if now && !invalid {
                spoiled[e] = true;
            }
            invalid = now;
        }
        let valid = TrackCornerMap::is_clean_reference_lap(w, w.count());
        Some(GridLap { time, t, v, spoiled, traffic, valid, source: source.to_string(), lap })
    }
}

/// One piece of a combined lap: from where to where (m along the lap; `to` before `from` is across the line), the time
/// of the pass it is made of and the lap that pass comes from, what its joins add, its slowest speed (m/s), and what
/// the best lap did on the same piece (NaN when that lap could not be timed there).
#[derive(Debug, Clone, PartialEq)]
pub struct CombinedPiece {
    pub from: f32,
    pub to: f32,
    pub time: f32,
    pub join: f32,
    pub lap: Arc<GridLap>,
    pub min_speed: f32,
    pub best_lap_time: f32,
    pub gain: f32,
    pub passes: i32,
}

/// The fastest corners put together into one lap (12 November 2026). The owner: "One player may have the fastest round
/// but he might not have the best corners ... We should be able to combine the fastest corners ... to create the
/// fastest theoretical lap. This should also work if there is only one player. Like when the player does not connect
/// to the PitCrew system and uses the program locally." This is that lap from the laps the app has itself: this
/// session's and the earlier sessions with the car here. The night does the same over every driver in the archive
/// (Server/tools/archive/combined_lap.py, read here as `FieldLap`); the rules are the same, and so are the numbers on
/// the same laps (tools/combined-lap-test).
///
///  - The lap is cut where a piece of work begins: a little before the braking point (or the lift) of a corner. So a
///    piece is a corner with the straight after it, the gain of a good exit lands in the same piece, and two pieces
///    meet where a car does the least: at speed, in a straight line, on the throttle. The piece across the line is the
///    end of a lap with the start of the same lap, so the pieces of one lap add up to its lap time.
///  - Per piece the quickest pass counts that a second pass backs up (ConfirmedBest's rule: one lucky or cut pass is
///    no target); not a pass off the track or under yellow, and not one in traffic while there are clean ones. The
///    best lap's own passes always count: that lap was driven.
///  - Where pieces of different laps meet, the lap has to be drivable. Arriving slower than the next pass set off:
///    that pass is driven that much slower until its own slowing down brings the two together (a slower car
///    accelerates harder, so keeping the gap is the careful side). Arriving faster: braking earlier. Both are added to
///    the time. The chain of passes with the least time in all is the combined lap, and it is never slower than the
///    best lap.
///
/// Not in it: tyres, fuel and setup. It is the lap that was shown to be possible piece by piece. On the archive, of
/// 123 drivers with twenty laps or more on one track, 34 drove the combined lap of their first half in their second
/// half, and those who got quicker at all closed nine tenths of the gap to it (median).
#[derive(Debug, Clone, PartialEq)]
pub struct CombinedLap {
    /// The combined lap (s).
    pub lap_time: f32,
    /// The best lap it is made beside: the quickest valid one of the laps given.
    pub best_lap: Arc<GridLap>,
    /// What making the pieces fit together added (s).
    pub joins: f32,
    /// How many laps it was chosen from.
    pub laps: i32,
    pub pieces: Vec<CombinedPiece>,
    /// The speed on every edge of the lap as driven then (m/s).
    pub speed: Vec<f32>,
}

struct Pass {
    piece: usize,
    seconds: f32,
    lap: usize,
    v: Vec<f32>,
    traffic: bool,
    road: bool,
}

impl Pass {
    fn clean(&self) -> bool {
        self.road && !self.traffic
    }
}

impl CombinedLap {
    pub const MIN_EDGES: usize = 50;
    /// 100 m: a shorter piece joins the one before it, and no piece starts this close to the line.
    pub const MIN_PIECE_BINS: i32 = 10;
    pub const MAX_CANDIDATES: usize = 4;
    pub const MAX_LAPS: usize = 200;
    /// m/s on average over a piece: a quicker pass comes from missing frames.
    pub const MAX_SPEED: f32 = 120.0;
    /// m/s: two passes this close at a border need no join.
    pub const SAME_SPEED: f32 = 0.05;
    pub const BRAKE_DEFAULT: f32 = 9.0;
    pub const BRAKE_MIN: f32 = 4.0;
    pub const BRAKE_MAX: f32 = 40.0;
    pub const SPEED_FLOOR: f32 = 1.0;

    pub fn best_lap_time(&self) -> f32 {
        self.best_lap.time
    }

    /// What the best lap leaves to the combined lap (s), never negative.
    pub fn gain(&self) -> f32 {
        (self.best_lap_time() - self.lap_time).max(0.0)
    }

    /// How many laps it is made of.
    pub fn laps_used(&self) -> usize {
        let mut seen: Vec<&Arc<GridLap>> = Vec::new();
        for p in &self.pieces {
            if !seen.iter().any(|l| Arc::ptr_eq(l, &p.lap)) {
                seen.push(&p.lap);
            }
        }
        seen.len()
    }

    /// How many sessions the laps it is made of come from.
    pub fn sources_used(&self) -> usize {
        let mut seen: Vec<&str> = Vec::new();
        for p in &self.pieces {
            if !seen.contains(&p.lap.source.as_str()) {
                seen.push(&p.lap.source);
            }
        }
        seen.len()
    }

    /// A piece with only one pass that counts: a lap to show, not yet one to hold a driver to.
    pub fn thin(&self) -> bool {
        self.laps < 3 || self.pieces.iter().any(|p| p.passes < 2)
    }

    /// The piece where the best lap leaves the most to the combined lap, or `None` when it leaves nothing anywhere.
    pub fn most_gain(&self) -> Option<&CombinedPiece> {
        let mut most: Option<&CombinedPiece> = None;
        for p in self.pieces.iter().filter(|p| p.gain > 0.0) {
            if most.map_or(true, |m| p.gain > m.gain) {
                most = Some(p);
            }
        }
        most
    }

    /// Where the pieces start on this map, as edges of the grid: at each corner that has an entry of its own (a
    /// braking point or a lift), where its stretch begins. A corner taken flat or straight out of the one before
    /// stays in that one's piece. None within [`Self::MIN_PIECE_BINS`] of the line or of the border before it.
    pub fn borders(map: &TrackCornerMap) -> Vec<i32> {
        let size = (map.track_length / GridLap::STEP).floor() as i32 + 1;
        let mut marks: Vec<i32> = Vec::new();
        let mut turns: Vec<_> = map.turns.iter().filter(|t| t.braked || t.lifted).collect();
        turns.sort_by(|a, b| a.segment_start.partial_cmp(&b.segment_start).unwrap_or(std::cmp::Ordering::Equal));
        for turn in turns {
            let m = (turn.segment_start / GridLap::STEP).round_ties_even() as i32;
            if m < Self::MIN_PIECE_BINS || m > size - 1 - Self::MIN_PIECE_BINS {
                continue;
            }
            if marks.last().is_some_and(|last| m - last < Self::MIN_PIECE_BINS) {
                continue;
            }
            marks.push(m);
        }
        marks
    }

    /// Every piece as the edges it runs over, in the order driven; the last one crosses the line. Without two borders
    /// the lap is one piece and there is nothing to combine.
    pub fn pieces_of(marks: &[i32], size: usize) -> Vec<Vec<usize>> {
        let mut pieces = Vec::new();
        if marks.len() < 2 {
            pieces.push((0..size).collect());
            return pieces;
        }
        let marks: Vec<usize> = marks.iter().map(|&m| m as usize).collect();
        for i in 0..marks.len() - 1 {
            pieces.push((marks[i]..=marks[i + 1]).collect());
        }
        let last = marks[marks.len() - 1];
        pieces.push((last..size).chain(0..=marks[0]).collect());
        pieces
    }

    fn measure(lap: &GridLap, index: usize, pieces: &[Vec<usize>]) -> Vec<Option<Rc<Pass>>> {
        let mut passes: Vec<Option<Rc<Pass>>> = vec![None; pieces.len()];
        for (k, edges) in pieces.iter().enumerate() {
            let (first, last) = (edges[0], edges[edges.len() - 1]);
            let seconds = if pieces.len() == 1 {
                lap.time
            } else {
                let (t0, t1) = (lap.t[first], lap.t[last]);
                if t0.is_nan() || t1.is_nan() {
                    continue;
                }
                // The piece across the line: from its start to the end of the lap, and from the line to its end
                if last > first {
                    t1 - t0
                } else {
                    lap.time - t0 + t1
                }
            };
            let length = (edges.len() - 1) as f32 * GridLap::STEP;
            if !(seconds > 0.0) || length / seconds > Self::MAX_SPEED {
                continue;
            }
            let mut v = vec![0.0f32; edges.len()];
            let (mut known, mut traffic, mut road) = (true, false, true);
            for (i, &e) in edges.iter().enumerate() {
                v[i] = lap.v[e];
                if v[i].is_nan() || v[i] < 0.0 {
                    known = false;
                }
                traffic |= lap.traffic[e];
                road &= !lap.spoiled[e];
            }
            if !known {
                continue;
            }
            passes[k] = Some(Rc::new(Pass { piece: k, seconds, lap: index, v, traffic, road }));
        }
        passes
    }

    /// ConfirmedBest on passes sorted by time: the index of the quickest one that a second pass backs up.
    pub fn trusted_from(seconds: &[f32]) -> usize {
        if seconds.len() < 2 {
            return 0;
        }
        for i in 0..(seconds.len() - 1).min(4) {
            if seconds[i + 1] - seconds[i] <= 0.12f32.max(seconds[i] * 0.02) {
                return i;
            }
        }
        1
    }

    fn candidates_of(passes: &[Rc<Pass>], own: Option<&Rc<Pass>>) -> (Vec<Rc<Pass>>, i32) {
        let by_time = |a: &Rc<Pass>, b: &Rc<Pass>| a.seconds.partial_cmp(&b.seconds).unwrap_or(std::cmp::Ordering::Equal);
        let mut clean: Vec<Rc<Pass>> = passes.iter().filter(|p| p.clean()).cloned().collect();
        clean.sort_by(by_time);
        // A piece only driven in traffic (a car that was only raced) is made of those passes: hindered is slower,
        // towed a little quicker, and the lap says it is thin there.
        let pool = if !clean.is_empty() {
            clean.clone()
        } else {
            let mut road: Vec<Rc<Pass>> = passes.iter().filter(|p| p.road).cloned().collect();
            road.sort_by(by_time);
            road
        };
        let start =
            if !pool.is_empty() { Self::trusted_from(&pool.iter().map(|p| p.seconds).collect::<Vec<_>>()) } else { 0 };
        let mut chosen: Vec<Rc<Pass>> = pool.into_iter().skip(start).take(Self::MAX_CANDIDATES).collect();
        if let Some(own) = own {
            if !chosen.iter().any(|p| Rc::ptr_eq(p, own)) {
                chosen.push(Rc::clone(own));
            }
        }
        (chosen, clean.len() as i32)
    }

    /// The quickest pass that counts between two edges of the grid (`to_edge` at or before `from_edge`: across the
    /// line), by the same rules as a piece of the combined lap: on the road, clean passes before passes in traffic,
    /// and the quickest one a second pass backs up. NaN when nobody passed it that way. For holding a driver's laps
    /// against a piece that was cut somewhere else (`FieldLap`).
    pub fn quickest_pass<'a>(laps: impl IntoIterator<Item = &'a GridLap>, from_edge: i32, to_edge: i32) -> f32 {
        let mut clean: Vec<f32> = Vec::new();
        let mut near: Vec<f32> = Vec::new();
        for lap in laps {
            let size = lap.size();
            if from_edge < 0 || to_edge < 0 || from_edge as usize >= size || to_edge as usize >= size {
                continue;
            }
            let (from, to) = (from_edge as usize, to_edge as usize);
            let (t0, t1) = (lap.t[from], lap.t[to]);
            if t0.is_nan() || t1.is_nan() {
                continue;
            }
            let seconds = if to > from { t1 - t0 } else { lap.time - t0 + t1 };
            if !(seconds > 0.0) {
                continue;
            }
            let (mut traffic, mut road) = (false, true);
            let mut e = from;
            for n in 0..=size {
                traffic |= lap.traffic[e];
                road &= !lap.spoiled[e];
                if e == to && n > 0 {
                    break;
                }
                e = (e + 1) % size;
            }
            if road {
                if traffic {
                    near.push(seconds);
                } else {
                    clean.push(seconds);
                }
            }
        }
        let mut pool = if !clean.is_empty() { clean } else { near };
        if pool.is_empty() {
            return f32::NAN;
        }
        pool.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        pool[Self::trusted_from(&pool)]
    }

    pub fn stretch_time(v: &[f32]) -> f64 {
        let mut sum = 0.0f64;
        for i in 0..v.len().saturating_sub(1) {
            sum += GridLap::STEP as f64 / (0.5 * (v[i] as f64 + v[i + 1] as f64)).max(Self::SPEED_FLOOR as f64);
        }
        sum
    }

    /// The pass with speeds b, entered at `arrive` instead of b[0]. Slower: it keeps that gap to its own speed until
    /// its own slowing down brings the two together. Not slower: as it was (borrowed).
    pub fn slowed(b: &[f32], arrive: f32) -> Cow<'_, [f32]> {
        let gap = b[0] - arrive;
        if gap < Self::SAME_SPEED {
            return Cow::Borrowed(b);
        }
        let mut driven = b.to_vec();
        let mut top = b[0];
        for i in 0..b.len() {
            top = top.max(b[i]);
            if i > 0 && b[i] <= top - gap {
                break;
            }
            driven[i] = (top - gap).max(Self::SPEED_FLOOR);
        }
        Cow::Owned(driven)
    }

    /// The pass with speeds a, that has to be down to `leave` at its end: it brakes earlier, as hard as `brake`
    /// (m/s²). Already slow enough there: as it was (borrowed).
    pub fn braked(a: &[f32], leave: f32, brake: f32) -> Cow<'_, [f32]> {
        if a[a.len() - 1] - leave < Self::SAME_SPEED {
            return Cow::Borrowed(a);
        }
        let mut driven = a.to_vec();
        for i in (0..a.len()).rev() {
            let cap = (leave * leave + 2.0 * brake * (a.len() - 1 - i) as f32 * GridLap::STEP).sqrt();
            if cap >= a[i] {
                break;
            }
            driven[i] = cap;
        }
        Cow::Owned(driven)
    }

    /// Seconds added where the pass with speeds a hands over to the pass with speeds b.
    pub fn join_cost(a: &[f32], b: &[f32], brake: f32) -> f64 {
        let (leaves, sets_off) = (a[a.len() - 1], b[0]);
        if leaves < sets_off {
            Self::stretch_time(&Self::slowed(b, leaves)) - Self::stretch_time(b)
        } else {
            Self::stretch_time(&Self::braked(a, sets_off, brake)) - Self::stretch_time(a)
        }
    }

    fn peak_braking(v: &[f32]) -> f32 {
        let mut most = 0.0f32;
        for i in 0..v.len().saturating_sub(3) {
            most = most.max((v[i] * v[i] - v[i + 3] * v[i + 3]) / (2.0 * 3.0 * GridLap::STEP));
        }
        most
    }

    /// One pass per piece with the least time in all, the joins between neighbours counted, round the lap.
    fn best_chain(candidates: &[Vec<Rc<Pass>>], brake: f32) -> Vec<Rc<Pass>> {
        if candidates.len() == 1 {
            let mut quickest = &candidates[0][0];
            for p in &candidates[0][1..] {
                if p.seconds < quickest.seconds {
                    quickest = p;
                }
            }
            return vec![Rc::clone(quickest)];
        }
        let mut cache: HashMap<(usize, usize, usize, usize), f64> = HashMap::new();
        let mut cost = |a: &Pass, b: &Pass| -> f64 {
            *cache.entry((a.piece, a.lap, b.piece, b.lap)).or_insert_with(|| Self::join_cost(&a.v, &b.v, brake))
        };

        let mut best_total = f64::MAX;
        let mut best_picks: Option<Vec<Rc<Pass>>> = None;
        for first in &candidates[0] {
            let mut reach: Vec<(f64, Vec<Rc<Pass>>)> = vec![(first.seconds as f64, vec![Rc::clone(first)])];
            for step_candidates in &candidates[1..] {
                let mut step: Vec<(f64, Vec<Rc<Pass>>)> = Vec::new();
                for p in step_candidates {
                    // The way here with the least time, the first of them when two are as quick
                    let mut least = 0;
                    let mut least_total = f64::NAN;
                    for (i, (total, picks)) in reach.iter().enumerate() {
                        let through = total + cost(&picks[picks.len() - 1], p);
                        if i == 0 || through < least_total {
                            least = i;
                            least_total = through;
                        }
                    }
                    let (total, picks) = &reach[least];
                    let mut longer = picks.clone();
                    longer.push(Rc::clone(p));
                    step.push((total + cost(&picks[picks.len() - 1], p) + p.seconds as f64, longer));
                }
                reach = step;
            }
            for (total, picks) in reach {
                let all = total + cost(&picks[picks.len() - 1], first);
                if all < best_total {
                    best_total = all;
                    best_picks = Some(picks);
                }
            }
        }
        best_picks.expect("every piece has a candidate")
    }

    /// The chosen passes driven as one lap: the lap time, what each piece takes more than its own pass because of its
    /// joins, and the speeds of every piece as driven then. What a piece carries to its end (it never slows down
    /// enough to lose the gap it started with) is handed on to the next piece, round the lap until it settles.
    pub fn assemble(seconds: &[f32], raw: &[Vec<f32>], brake: f32) -> (f64, Vec<f64>, Vec<Vec<f32>>) {
        let k = raw.len();
        let mut driven: Vec<Vec<f32>> = raw.to_vec();
        if k == 1 {
            return (seconds[0] as f64, vec![0.0], driven);
        }
        for _round in 0..3 {
            for i in 0..k {
                let arrive = driven[(i + k - 1) % k][driven[(i + k - 1) % k].len() - 1];
                driven[i] = Self::slowed(&raw[i], arrive).into_owned();
            }
        }
        for i in 0..k {
            let leave = driven[(i + 1) % k][0];
            driven[i] = Self::braked(&driven[i], leave, brake).into_owned();
        }
        let extra: Vec<f64> =
            (0..k).map(|i| (Self::stretch_time(&driven[i]) - Self::stretch_time(&raw[i])).max(0.0)).collect();
        let total = seconds.iter().map(|&s| s as f64).sum::<f64>() + extra.iter().sum::<f64>();
        (total, extra, driven)
    }

    /// The combined lap of these laps (one car, one track, one kind of weather), cut at `borders`. `None` when there
    /// is no lap to make: no valid lap among them, or a piece nobody could be timed on.
    pub fn build(given: &[Arc<GridLap>], borders: &[i32]) -> Option<CombinedLap> {
        let mut laps: Vec<Arc<GridLap>> = given.iter().filter(|l| l.time > 0.0).cloned().collect();
        laps.sort_by(|a, b| a.time.partial_cmp(&b.time).unwrap_or(std::cmp::Ordering::Equal));
        laps.truncate(Self::MAX_LAPS);
        if laps.is_empty() {
            return None;
        }
        // The size most laps have, the first of them when two are as common
        let mut sizes: Vec<(usize, usize)> = Vec::new();
        for l in &laps {
            match sizes.iter_mut().find(|s| s.0 == l.size()) {
                Some(s) => s.1 += 1,
                None => sizes.push((l.size(), 1)),
            }
        }
        let mut size = sizes[0];
        for s in &sizes[1..] {
            if s.1 > size.1 {
                size = *s;
            }
        }
        let size = size.0;
        laps.retain(|l| l.size() == size);
        if size < Self::MIN_EDGES {
            return None;
        }
        let best_index = laps.iter().position(|l| l.valid)?; // sorted by time: the quickest lap that counts
        let mut marks: Vec<i32> =
            borders.iter().copied().filter(|&m| m >= Self::MIN_PIECE_BINS && m <= size as i32 - 1 - Self::MIN_PIECE_BINS).collect();
        marks.sort();
        let pieces = Self::pieces_of(&marks, size);
        let k = pieces.len();

        let mut by_piece: Vec<Vec<Rc<Pass>>> = vec![Vec::new(); k];
        let mut of_lap: Vec<Vec<Option<Rc<Pass>>>> = Vec::new();
        for (i, lap) in laps.iter().enumerate() {
            let passes = Self::measure(lap, i, &pieces);
            for p in passes.iter().flatten() {
                by_piece[p.piece].push(Rc::clone(p));
            }
            of_lap.push(passes);
        }

        let mut candidates: Vec<Vec<Rc<Pass>>> = Vec::new();
        let mut clean_passes = vec![0i32; k];
        for piece in 0..k {
            let (chosen, clean) = Self::candidates_of(&by_piece[piece], of_lap[best_index][piece].as_ref());
            if chosen.is_empty() {
                return None;
            }
            candidates.push(chosen);
            clean_passes[piece] = clean;
        }

        let mut braking: Vec<f32> =
            candidates.iter().flatten().map(|p| Self::peak_braking(&p.v)).filter(|&b| b >= 2.0).collect();
        braking.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
        let brake = if braking.is_empty() {
            Self::BRAKE_DEFAULT
        } else {
            let middle = if braking.len() % 2 == 1 {
                braking[braking.len() / 2]
            } else {
                (braking[braking.len() / 2 - 1] + braking[braking.len() / 2]) / 2.0
            };
            middle.clamp(Self::BRAKE_MIN, Self::BRAKE_MAX)
        };

        let mut picks = Self::best_chain(&candidates, brake);
        let (mut total, mut extra, mut driven) = Self::assemble(
            &picks.iter().map(|p| p.seconds).collect::<Vec<_>>(),
            &picks.iter().map(|p| p.v.clone()).collect::<Vec<_>>(),
            brake,
        );
        let best = Arc::clone(&laps[best_index]);
        let own = &of_lap[best_index];
        if total >= best.time as f64 {
            // Nothing beats the best lap: the combined lap is that lap. Where it could not be timed on a piece the
            // chain's pass stands in for the speeds; the lap time is the lap's own.
            picks = picks.iter().enumerate().map(|(i, p)| own[i].as_ref().unwrap_or(p).clone()).collect();
            total = best.time as f64;
            extra = vec![0.0; k];
            driven = picks.iter().map(|p| p.v.clone()).collect();
        }

        let mut result = Vec::new();
        let mut speed = vec![f32::NAN; size];
        for piece in 0..k {
            let pick = &picks[piece];
            let mine = own[piece].as_ref();
            let join = extra[piece] as f32;
            let edges = &pieces[piece];
            result.push(CombinedPiece {
                from: edges[0] as f32 * GridLap::STEP,
                to: edges[edges.len() - 1] as f32 * GridLap::STEP,
                time: pick.seconds,
                join,
                lap: Arc::clone(&laps[pick.lap]),
                min_speed: pick.v.iter().copied().fold(f32::INFINITY, f32::min),
                best_lap_time: mine.map_or(f32::NAN, |m| m.seconds),
                gain: mine.map_or(f32::NAN, |m| m.seconds - pick.seconds - join),
                passes: clean_passes[piece],
            });
            for (i, &e) in edges.iter().enumerate() {
                speed[e] = if speed[e].is_nan() { driven[piece][i] } else { speed[e].min(driven[piece][i]) };
            }
        }
        Some(CombinedLap {
            lap_time: total as f32,
            best_lap: best,
            joins: extra.iter().sum::<f64>() as f32,
            laps: laps.len() as i32,
            pieces: result,
            speed,
        })
    }
}

#[cfg(test)]
mod tests {
    //! tools/combined-lap-test: laps made by formula. The numbers in "the night's numbers" come from the night's own
    //! version on the same laps (Server/tools/archive/combined_lap.py): the app and the night have to give the same
    //! lap.
    use super::*;
    use crate::coaching::shared::testing::Window;
    use crate::coaching::track_corner_map::TrackTurn;

    const LENGTH: i32 = 2000;
    const SIZE: usize = (LENGTH / 10 + 1) as usize;
    const BRAKING_POINTS: [i32; 3] = [400, 1000, 1600]; // three corners: flat out up to each, 100 m of braking, then accelerating again
    const MARKS: [i32; 3] = [37, 97, 157]; // where the night cuts these laps
    const TOP: [f64; 3] = [60.0, 60.0, 60.0];

    /// m/s on every 10 m edge of a lap with the given slowest speed in each of the three corners.
    fn speeds(slowest: [f64; 3], top: [f64; 3]) -> Vec<f64> {
        let mut points: Vec<(f64, f64)> = Vec::new();
        for i in 0..3 {
            points.push((BRAKING_POINTS[i] as f64, top[i]));
            points.push((BRAKING_POINTS[i] as f64 + 100.0, slowest[i]));
        }
        let last = points[points.len() - 1];
        points.insert(0, (last.0 - LENGTH as f64, last.1));
        let second = points[1];
        points.push((second.0 + LENGTH as f64, second.1));
        let mut v = vec![0.0; SIZE];
        for (e, speed) in v.iter_mut().enumerate() {
            let d = e as f64 * 10.0;
            for i in 0..points.len() - 1 {
                if points[i].0 <= d && d <= points[i + 1].0 {
                    *speed = points[i].1 + (points[i + 1].1 - points[i].1) * (d - points[i].0) / (points[i + 1].0 - points[i].0);
                    break;
                }
            }
        }
        v
    }

    struct Made {
        slowest: [f64; 3],
        top: [f64; 3],
        traffic: Option<(i32, i32)>,
        off: Option<(i32, i32)>,
        source: &'static str,
        number: i32,
        valid: bool,
    }

    fn made(slowest: [f64; 3]) -> Made {
        Made { slowest, top: TOP, traffic: None, off: None, source: "session", number: 0, valid: true }
    }

    impl Made {
        fn number(mut self, number: i32) -> Self {
            self.number = number;
            self
        }
        fn source(mut self, source: &'static str) -> Self {
            self.source = source;
            self
        }
        fn top(mut self, top: [f64; 3]) -> Self {
            self.top = top;
            self
        }
        fn traffic(mut self, from: i32, to: i32) -> Self {
            self.traffic = Some((from, to));
            self
        }
        fn off(mut self, from: i32, to: i32) -> Self {
            self.off = Some((from, to));
            self
        }
        fn invalid(mut self) -> Self {
            self.valid = false;
            self
        }
        fn lap(self) -> Arc<GridLap> {
            let mut v = speeds(self.slowest, self.top);
            let mut t = vec![0.0f64; SIZE];
            for i in 0..SIZE - 1 {
                t[i + 1] = t[i] + 10.0 / (0.5 * (v[i] + v[i + 1]));
            }
            let lap_time = t[SIZE - 1];
            // The night has nothing measured on the line itself and takes the neighbour's speed there
            v[0] = v[1];
            v[SIZE - 1] = v[SIZE - 2];
            let flags = |range: Option<(i32, i32)>| -> Vec<bool> {
                (0..SIZE as i32).map(|e| range.is_some_and(|(a, b)| e * 10 >= a && e * 10 <= b)).collect()
            };
            Arc::new(GridLap::new(
                lap_time as f32,
                t.iter().map(|&x| x as f32).collect(),
                v.iter().map(|&x| x as f32).collect(),
                Some(flags(self.off)),
                Some(flags(self.traffic)),
                self.valid,
                self.source,
                self.number,
            ))
        }
    }

    fn lap(slowest: [f64; 3], number: i32) -> Arc<GridLap> {
        made(slowest).number(number).lap()
    }

    fn by_formula(i: i32) -> Arc<GridLap> {
        made([30.0 + (i * 7 % 5) as f64 * 1.3, 30.0 + (i * 3 % 7) as f64 * 0.9, 30.0 + (i * 5 % 6) as f64 * 1.1])
            .top([58.0 + (i % 4) as f64, 59.0 + (i * 2 % 3) as f64, 60.0 - (i % 3) as f64 * 0.8])
            .number(i)
            .lap()
    }

    struct Expected {
        combined: f32,
        best: f32,
        joins: f32,
        laps_used: usize,
        pieces: [(i32, f32, f32); 3],
    }

    // ── The night's numbers (combined_lap.py on the same laps, cut at the same edges) ──
    const TWO_DRIVERS: Expected = Expected {
        combined: 42.5710,
        best: 43.6590,
        joins: 0.0010,
        laps_used: 2,
        pieces: [(370, 12.7690, 0.0010), (970, 12.7720, 0.0000), (1570, 17.0290, 0.0000)],
    };
    const TWELVE_LAPS: Expected = Expected {
        combined: 42.7210,
        best: 43.3440,
        joins: 0.0040,
        laps_used: 2,
        pieces: [(370, 12.7840, 0.0030), (970, 12.8970, 0.0020), (1570, 17.0360, 0.0000)],
    };
    const SIXTEEN_CLEAN: Expected = Expected {
        combined: 41.6580,
        best: 43.3440,
        joins: 0.0050,
        laps_used: 3,
        pieces: [(370, 12.3080, 0.0010), (970, 12.3100, 0.0020), (1570, 17.0360, 0.0020)],
    };

    fn assert_same(lap: Option<&CombinedLap>, want: &Expected) {
        let lap = lap.expect("a combined lap");
        let detail = format!(
            "combined {:.4} best {:.4} joins {:.4} from {} laps; {}",
            lap.lap_time,
            lap.best_lap_time(),
            lap.joins,
            lap.laps_used(),
            lap.pieces.iter().map(|p| format!("[{:.0} {:.4} +{:.4}]", p.from, p.time, p.join)).collect::<Vec<_>>().join(" ")
        );
        assert_eq!(lap.pieces.len(), want.pieces.len(), "{detail}");
        assert!((lap.lap_time - want.combined).abs() < 0.002, "{detail}");
        assert!((lap.best_lap_time() - want.best).abs() < 0.002, "{detail}");
        assert!((lap.joins - want.joins).abs() < 0.002, "{detail}");
        assert_eq!(lap.laps_used(), want.laps_used, "{detail}");
        for (piece, want) in lap.pieces.iter().zip(&want.pieces) {
            assert_eq!(piece.from as i32, want.0, "{detail}");
            assert!((piece.time - want.1).abs() < 0.002 && (piece.join - want.2).abs() < 0.002, "{detail}");
        }
    }

    fn twelve() -> Vec<Arc<GridLap>> {
        (0..12).map(by_formula).collect()
    }

    fn with(mut laps: Vec<Arc<GridLap>>, more: Vec<Arc<GridLap>>) -> Vec<Arc<GridLap>> {
        laps.extend(more);
        laps
    }

    fn spoiled_ones() -> Vec<Arc<GridLap>> {
        vec![
            made([39.0, 29.0, 29.0]).traffic(370, 970).number(20).lap(),
            made([38.9, 29.0, 29.0]).traffic(370, 970).number(21).lap(),
            made([29.0, 39.0, 29.0]).off(980, 1560).number(22).lap(),
            made([29.0, 38.9, 29.0]).off(980, 1560).number(23).lap(),
        ]
    }

    fn clean_ones() -> Vec<Arc<GridLap>> {
        vec![lap([39.0, 29.0, 29.0], 20), lap([38.9, 29.0, 29.0], 21), lap([29.0, 39.0, 29.0], 22), lap([29.0, 38.9, 29.0], 23)]
    }

    #[test]
    fn two_drivers_each_quick_somewhere_else_give_the_nights_lap() {
        let two_drivers = vec![
            made([36.0, 30.0, 30.0]).source("a").lap(),
            made([35.8, 30.0, 30.0]).source("a").number(1).lap(),
            made([30.0, 36.0, 36.0]).source("b").lap(),
            made([30.0, 35.8, 35.8]).source("b").number(1).lap(),
        ];
        let first = CombinedLap::build(&two_drivers, &MARKS);
        assert_same(first.as_ref(), &TWO_DRIVERS);
        let first = first.unwrap();
        // It is made of two laps from two sessions, and quicker than either drove
        assert_eq!((first.laps_used(), first.sources_used()), (2, 2));
        assert!(first.lap_time < first.best_lap_time() - 0.2 && first.gain() > 1.0 && !first.thin());
        // The piece where the best lap leaves the most is the first corner
        let most = first.most_gain().unwrap();
        assert!(most.from == 370.0 && most.gain > 0.2);
        // The pieces of the combined lap and their joins add up to it
        assert!((first.pieces.iter().map(|p| p.time + p.join).sum::<f32>() - first.lap_time).abs() < 0.002);
    }

    #[test]
    fn twelve_laps_with_different_top_speeds_give_the_nights_lap() {
        let second = CombinedLap::build(&twelve(), &MARKS);
        assert_same(second.as_ref(), &TWELVE_LAPS);
        let second = second.unwrap();
        assert!(second.speed.len() == SIZE && second.speed.iter().all(|&s| s > 0.0), "every edge of it has a speed");

        // Four laps that would be the quickest through a piece: two with a car close through the first piece, two
        // across the grass in the second. They must not count; with nothing wrong with them, they do.
        let third = CombinedLap::build(&with(twelve(), spoiled_ones()), &MARKS);
        assert_same(third.as_ref(), &TWELVE_LAPS);
        let fourth = CombinedLap::build(&with(twelve(), clean_ones()), &MARKS);
        assert_same(fourth.as_ref(), &SIXTEEN_CLEAN);
    }

    #[test]
    fn the_rules_one_by_one() {
        let alone = CombinedLap::build(&[lap([30.0, 30.0, 30.0], 0)], &MARKS).unwrap();
        assert!(alone.gain() == 0.0 && alone.thin() && alone.laps_used() == 1, "one lap is its own combined lap, and thin");
        assert!((alone.lap_time - alone.best_lap_time()).abs() < 1e-4);
        assert!(alone.most_gain().is_none());

        let backed = vec![lap([36.0, 30.0, 30.0], 0), lap([35.8, 30.0, 30.0], 1), lap([30.0, 36.0, 36.0], 2), lap([30.0, 35.8, 35.8], 3)];
        let one_driver = CombinedLap::build(&backed, &MARKS).unwrap();
        assert!(one_driver.laps_used() == 2 && one_driver.sources_used() == 1 && !one_driver.thin() && one_driver.gain() > 1.0);

        let without = one_driver;
        let with_cut = CombinedLap::build(&with(backed.clone(), vec![lap([50.0, 28.0, 28.0], 4)]), &MARKS).unwrap();
        assert!((with_cut.lap_time - without.lap_time).abs() < 1e-4, "a lone quick pass is no target (a chicane cut once)");
        let cut_twice =
            CombinedLap::build(&with(backed.clone(), vec![lap([50.0, 28.0, 28.0], 4), lap([49.8, 28.0, 28.0], 5)]), &MARKS).unwrap();
        assert!(cut_twice.lap_time < without.lap_time - 0.3, "done twice it is a way through that corner");
        let best_alone = lap([50.0, 36.0, 36.0], 9);
        let with_best = CombinedLap::build(
            &[lap([36.0, 30.0, 30.0], 0), lap([35.8, 30.0, 30.0], 1), lap([30.0, 35.0, 35.0], 2), Arc::clone(&best_alone)],
            &MARKS,
        )
        .unwrap();
        assert!(with_best.lap_time <= best_alone.time + 1e-4, "the best lap counts whole, also where nothing backs it up");

        let everywhere = |slowest: [f64; 3], number: i32| made(slowest).traffic(0, 2000).number(number).lap();
        let raced = vec![
            everywhere([30.0, 30.0, 30.0], 0),
            everywhere([33.0, 30.0, 30.0], 1),
            everywhere([30.0, 33.0, 33.0], 2),
            everywhere([32.9, 30.0, 30.0], 3),
            everywhere([30.0, 32.9, 32.9], 4),
        ];
        let only_traffic = CombinedLap::build(&raced, &MARKS).unwrap();
        assert!(only_traffic.thin() && only_traffic.gain() > 0.1 && only_traffic.pieces.iter().all(|p| p.passes == 0));

        // Through the pits or taken away by the game: its time is no lap time
        let invalid_quick = made([40.0, 40.0, 40.0]).invalid().number(7).lap();
        let with_invalid =
            CombinedLap::build(&[lap([30.0, 30.0, 30.0], 0), lap([30.1, 30.0, 30.0], 1), Arc::clone(&invalid_quick)], &MARKS).unwrap();
        assert!((with_invalid.best_lap_time() - lap([30.1, 30.0, 30.0], 0).time).abs() < 1e-4);
        assert!(CombinedLap::build(&[invalid_quick], &MARKS).is_none(), "no valid lap at all: no combined lap");
        assert!(CombinedLap::build(&[], &MARKS).is_none());
        let whole = CombinedLap::build(&twelve(), &[37]).unwrap();
        assert!(whole.gain() == 0.0 && whole.pieces.len() == 1, "without two borders the lap is one piece");
    }

    #[test]
    fn joins_slow_the_next_pass_or_brake_the_one_before() {
        let b = [50.0f32, 50.0, 50.0, 50.0, 40.0, 30.0];
        assert_eq!(&*CombinedLap::slowed(&b, 40.0), &[40.0, 40.0, 40.0, 40.0, 40.0, 30.0]);
        assert!(matches!(CombinedLap::slowed(&b, 50.0), Cow::Borrowed(_)));
        assert!(matches!(CombinedLap::slowed(&b, 55.0), Cow::Borrowed(_)));
        // While it still accelerates the gap stays under its top speed
        assert_eq!(&*CombinedLap::slowed(&[50.0, 55.0, 60.0, 58.0, 30.0], 45.0), &[45.0, 50.0, 55.0, 55.0, 30.0]);
        // What that costs (the night: 0.177778 s)
        assert!((CombinedLap::join_cost(&[30.0, 40.0], &b, 9.0) - 0.177778).abs() < 1e-5);
        let a = [40.0f32, 50.0, 60.0, 60.0];
        let early = CombinedLap::braked(&a, 50.0, 10.0);
        assert!(early[3] == 50.0 && (early[2] - 2700.0f32.sqrt()).abs() < 1e-4 && early[0] == 40.0 && early[1] == 50.0);
        assert!(matches!(CombinedLap::braked(&a, 60.0, 10.0), Cow::Borrowed(_)));
        // What that costs (the night: 0.043820 s)
        assert!((CombinedLap::join_cost(&a, &[50.0, 40.0], 10.0) - 0.043820).abs() < 1e-5);
        let (total, extra, driven) = CombinedLap::assemble(
            &[10.0, 10.0, 10.0],
            &[vec![40.0, 44.0, 48.0], vec![60.0, 61.0, 62.0], vec![62.0, 62.0, 30.0, 40.0]],
            9.0,
        );
        // What a piece never loses is carried into the next
        assert_eq!(driven[1], [48.0, 49.0, 50.0]);
        assert_eq!(driven[2], [50.0, 50.0, 30.0, 40.0]);
        assert!(extra[1] > 0.0 && extra[2] > 0.0 && (total - 30.0 - extra.iter().sum::<f64>()).abs() < 1e-9);
        // The quickest pass a second one backs up
        assert_eq!(CombinedLap::trusted_from(&[10.0, 10.05, 10.4]), 0);
        assert_eq!(CombinedLap::trusted_from(&[9.0, 10.0, 10.05]), 1);
        assert_eq!(CombinedLap::trusted_from(&[9.0]), 0);
        assert_eq!(CombinedLap::trusted_from(&[9.0, 10.0, 11.0, 12.0, 13.0, 14.0]), 1);
        assert!((CombinedLap::stretch_time(&[10.0, 10.0, 0.0]) - (1.0 + 2.0)).abs() < 1e-12);
    }

    /// A small generator of the same numbers on every run (the C# test uses `new Random(12)`; any laps will do).
    struct Rng(u64);
    impl Rng {
        fn next(&mut self) -> f64 {
            self.0 = self.0.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
            ((self.0 >> 11) as f64) / ((1u64 << 53) as f64)
        }
    }

    #[test]
    fn never_slower_than_the_best_lap_never_quicker_than_the_quickest_pieces() {
        let mut rng = Rng(12);
        for round in 0..25 {
            let count = 2 + (rng.next() * 13.0) as i32;
            let laps: Vec<Arc<GridLap>> = (0..count)
                .map(|i| {
                    made([27.0 + rng.next() * 10.0, 27.0 + rng.next() * 10.0, 27.0 + rng.next() * 10.0])
                        .top([57.0 + rng.next() * 5.0, 57.0 + rng.next() * 5.0, 57.0 + rng.next() * 5.0])
                        .number(i)
                        .lap()
                })
                .collect();
            let lap = CombinedLap::build(&laps, &MARKS).expect("a lap");
            let mut quickest = 0.0f32;
            for (from, to) in [(37usize, 97usize), (97, 157), (157, 37)] {
                quickest += laps
                    .iter()
                    .map(|l| if to > from { l.t[to] - l.t[from] } else { l.time - l.t[from] + l.t[to] })
                    .fold(f32::INFINITY, f32::min);
            }
            let best = laps.iter().map(|l| l.time).fold(f32::INFINITY, f32::min);
            assert!(lap.lap_time <= best + 1e-4 && lap.lap_time >= quickest - 1e-3, "round {round}: {} against {best} and {quickest}", lap.lap_time);
        }
    }

    #[test]
    fn a_drivers_laps_against_a_piece_cut_somewhere_else() {
        fn refs(laps: &[Arc<GridLap>]) -> Vec<&GridLap> {
            laps.iter().map(|l| &**l).collect()
        }
        let spoiled = with(twelve(), spoiled_ones());
        let clean = with(twelve(), clean_ones());
        assert!((CombinedLap::quickest_pass(refs(&spoiled), 37, 97) - TWELVE_LAPS.pieces[0].1).abs() < 0.002);
        assert!((CombinedLap::quickest_pass(refs(&clean), 37, 97) - SIXTEEN_CLEAN.pieces[0].1).abs() < 0.002);
        // Across the line too, and nothing for edges that are not on the lap
        let twelve = twelve();
        assert!((CombinedLap::quickest_pass(refs(&twelve), 157, 37) - TWELVE_LAPS.pieces[2].1).abs() < 0.002);
        assert!(CombinedLap::quickest_pass(refs(&twelve), 157, 900).is_nan());
        assert!(CombinedLap::quickest_pass(refs(&twelve), -1, 37).is_nan());
    }

    #[test]
    fn the_pieces_start_where_a_corner_has_an_entry_of_its_own() {
        let turn = |number: i32, segment_start: f32, braked: bool, lifted: bool| TrackTurn {
            number,
            segment_start,
            braked,
            lifted,
            ..Default::default()
        };
        let map = TrackCornerMap {
            track_length: 2000.0,
            turns: vec![
                turn(1, 40.0, true, false),    // too close to the line
                turn(2, 375.0, true, false),   // 37.5 → edge 38 (to the even one)
                turn(3, 420.0, false, true),   // within 100 m of the border before it
                turn(4, 965.0, false, true),   // 96.5 → edge 96
                turn(5, 1300.0, false, false), // flat: stays in the piece before
                turn(6, 1574.0, true, false),
                turn(7, 1950.0, true, false), // too close to the line
            ],
            ..Default::default()
        };
        assert_eq!(CombinedLap::borders(&map), [38, 96, 157]);
        assert_eq!(CombinedLap::pieces_of(&[2, 5], 8), [vec![2, 3, 4, 5], vec![5, 6, 7, 0, 1, 2]]);
        assert_eq!(CombinedLap::pieces_of(&[3], 5), [vec![0, 1, 2, 3, 4]]);
    }

    #[test]
    fn a_lap_of_a_trace_window_becomes_a_grid_lap() {
        // 600 m at 30 m/s: a window of the lap from the line to the line, on the 2 m grid, with a point to spare
        let count = 302;
        let mut w = Window::new(600.0, count);
        for i in 0..count {
            w.time[i] = 100.0 + i as f32 * 2.0 / 30.0;
            w.speed[i] = 30.0;
        }
        // Traffic from 100 to 120 m, wide at 300 m, and the game takes the lap at 400 m (the flag stays on after)
        for i in 50..=60 {
            w.flags[i] |= trace_flags::TRAFFIC;
        }
        w.flags[150] |= trace_flags::WIDE;
        for i in 200..count {
            w.flags[i] |= trace_flags::INVALIDATED;
        }
        let lap = GridLap::from_window(Some(&w), 600.0, 1, "history:412").expect("a lap");
        assert_eq!((lap.size(), lap.lap, lap.source.as_str()), (61, 1, "history:412"));
        assert!((lap.time - 20.0).abs() < 1e-3 && lap.t[0] == 0.0 && (lap.t[30] - 10.0).abs() < 1e-3);
        assert!(lap.v.iter().all(|&v| v == 30.0));
        let on = |flags: &[bool]| flags.iter().enumerate().filter(|(_, &f)| f).map(|(e, _)| e).collect::<Vec<_>>();
        assert_eq!(on(&lap.traffic), [10, 11, 12]);
        assert_eq!(on(&lap.spoiled), [30, 40], "wide, and where the lap was taken away: not the rest of the invalid lap");
        assert!(!lap.valid, "the game took the lap");

        let clean = Window { flags: vec![0; count], ..w.clone() };
        assert!(GridLap::from_window(Some(&clean), 600.0, 1, "session").unwrap().valid);
        assert!(GridLap::from_window(None::<&Window>, 600.0, 1, "session").is_none(), "the trace does not hold the lap in one piece");
        assert!(GridLap::from_window(Some(&clean), 400.0, 1, "session").is_none(), "no track of that length");
    }
}
