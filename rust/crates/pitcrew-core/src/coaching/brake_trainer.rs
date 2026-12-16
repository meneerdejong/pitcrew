//! Distance-based brake pressure training (Coaching/BrakeTrainer.cs).
use super::{
    CornerCoach, CornerCoachOutput, CornerRun, PressureBand, SessionTrace, TrackCornerMap,
};
use std::collections::HashMap;
use std::sync::Arc;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BrakeTraceSource {
    Own,
    Reference,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BrakeMeterPhase {
    Approach,
    Braking,
    Result,
}

pub struct BrakeTrace {
    pub turn: i32,
    pub source: BrakeTraceSource,
    pub start: f32,
    pub length: f32,
    pub target: Vec<f32>,
    pub peak: f32,
    pub tolerance: f32,
}

impl BrakeTrace {
    pub fn target_at(&self, x: f32) -> f32 {
        if x < 0.0 || x > self.length || self.target.is_empty() {
            return 0.0;
        }
        let f = x / SessionTrace::STEP;
        let i = (f as usize).min(self.target.len() - 1);
        let y = self.target[i];
        self.target
            .get(i + 1)
            .map_or(y, |next| y + (next - y) * (f - i as f32))
    }

    pub fn spoken(pressure: f32) -> f32 {
        ((pressure * 20.0).round_ties_even() / 20.0).clamp(0.05, 1.0)
    }

    pub fn from_run(
        run: &CornerRun,
        map: &TrackCornerMap,
        source: BrakeTraceSource,
    ) -> Option<Self> {
        let w = run.window()?;
        let bp = run.brake_point?;
        if w.count() < 3 {
            return None;
        }
        let start = map.normalize(w.start_u);
        let index = |point| w.index_at(w.start_u + map.forward(start, point));
        let i0 = index(bp);
        let i1 = index(run.brake_release.unwrap_or(run.apex_point));
        if i1 < i0 + 2 {
            return None;
        }
        // Smooth over the nearest five samples, then scale to the peak Jack actually calls.
        let mut target = Vec::with_capacity(i1 - i0 + 1);
        let mut max = 0.0_f32;
        for i in i0..=i1 {
            let samples = &w.brake[i.saturating_sub(2).max(i0)..=(i + 2).min(i1)];
            let pressure = samples.iter().sum::<f32>() / samples.len() as f32;
            max = max.max(pressure);
            target.push(pressure);
        }
        if max < 0.05 {
            return None;
        }
        let band = run.pressure();
        let peak = Self::spoken(band.map_or(run.peak_brake, |b| b.target()));
        for value in &mut target {
            *value = (*value * (peak / max)).clamp(0.0, 1.0);
        }
        let spread = band.map_or(0.0, |b| (b.high - b.low) / 2.0);
        Some(Self {
            turn: run.turn_number,
            source,
            start: map.normalize(bp),
            length: (target.len() - 1) as f32 * SessionTrace::STEP,
            target,
            peak,
            tolerance: (PressureBand::SLACK + spread).clamp(0.06, 0.15),
        })
    }
}

#[derive(Debug, Clone, Copy)]
pub struct BrakeMeterState {
    pub phase: BrakeMeterPhase,
    pub turn: i32,
    pub source: BrakeTraceSource,
    pub pressure: f32,
    pub target: f32,
    pub low: f32,
    pub high: f32,
    pub next: f32,
    pub progress: f32,
    pub score: f32,
}

impl BrakeMeterState {
    pub fn verdict(&self) -> i32 {
        if self.phase == BrakeMeterPhase::Approach {
            i32::from(self.pressure >= BrakeTrainer::BRAKE_ON)
        } else if self.pressure < self.low {
            -1
        } else {
            i32::from(self.pressure > self.high)
        }
    }
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum BrakeZoneVerdict {
    None,
    Good,
    Early,
    Late,
    Soft,
    Hard,
    ReleaseEarly,
    ReleaseLate,
}

#[derive(Debug, Clone, Copy)]
pub struct BrakeZoneResult {
    pub turn: i32,
    pub source: BrakeTraceSource,
    pub score: f32,
    pub early_metres: Option<f32>,
    pub late_metres: Option<f32>,
    pub peak_under: f32,
    pub peak_over: f32,
    pub bleed_under: f32,
    pub bleed_over: f32,
    pub peak: f32,
}

impl BrakeZoneResult {
    pub fn verdict(&self) -> BrakeZoneVerdict {
        use BrakeZoneVerdict::*;
        if self.early_metres.is_some_and(|m| m >= 15.0) {
            return Early;
        }
        if self.late_metres.is_some_and(|m| m >= 10.0) {
            return Late;
        }
        let mut worst = (self.peak_under, Soft);
        for error in [
            (self.peak_over, Hard),
            (self.bleed_under, ReleaseEarly),
            (self.bleed_over, ReleaseLate),
        ] {
            if error.0 > worst.0 {
                worst = error;
            }
        }
        if worst.0 >= 0.4 {
            if worst.1 == Hard && self.peak >= 0.975 {
                ReleaseLate
            } else {
                worst.1
            }
        } else if self.score >= 0.7 {
            Good
        } else {
            None
        }
    }
}

struct CachedTrace {
    run: Arc<CornerRun>,
    band: Option<PressureBand>,
    trace: Option<Arc<BrakeTrace>>,
}

#[derive(Default)]
struct Segment {
    frames: u32,
    under: u32,
    over: u32,
}

impl Segment {
    fn record(&mut self, brake: f32, low: f32, high: f32) {
        self.frames += 1;
        self.under += u32::from(brake < low);
        self.over += u32::from(brake > high);
    }
    fn share(&self, n: u32) -> f32 {
        n as f32 / self.frames.max(1) as f32
    }
}

struct Scoring {
    turn: i32,
    source: BrakeTraceSource,
    peak: f32,
    early: Option<f32>,
    late: Option<f32>,
    braked: bool,
    frames: u32,
    in_zone: u32,
    attack: Segment,
    bleed: Segment,
}

#[derive(Default)]
pub struct BrakeTrainer {
    cache: HashMap<i32, CachedTrace>,
    map: Option<Arc<TrackCornerMap>>,
    traces: Vec<Arc<BrakeTrace>>,
    scoring: Option<Scoring>,
    early: Option<(i32, f32)>,
    finished_turn: Option<i32>,
    result: Option<(BrakeMeterState, f32)>,
    finished: Option<BrakeZoneResult>,
    pub next_brake: Option<(i32, f32)>,
}

impl BrakeTrainer {
    const BRAKE_ON: f32 = 0.10;
    const MIN_LEAD: f32 = 30.0;
    const TAIL: f32 = 4.0;
    const FINISHED_CLEAR: f32 = 60.0;
    const RESULT_SECONDS: f32 = 1.6;

    pub fn reset(&mut self) {
        *self = Self::default();
    }

    pub fn take_finished(&mut self) -> Option<BrakeZoneResult> {
        self.finished.take()
    }

    fn trace_for<O: CornerCoachOutput>(
        &mut self,
        turn: i32,
        map: &TrackCornerMap,
        coach: &mut CornerCoach<O>,
    ) -> Option<Arc<BrakeTrace>> {
        // A stored best can lack its pressure samples. Use the best valid pass with a trace
        // from this session then. Only reach for the rival if there is no own best at all.
        let (run, source) = match coach.best_run(turn) {
            Some(best) if !best.braked() => return None,
            Some(best) if best.window().is_some() => (best.clone(), BrakeTraceSource::Own),
            Some(_) => {
                let fastest = coach
                    .session_runs(turn)
                    .iter()
                    .filter(|r| r.valid.get() && r.braked() && r.window().is_some())
                    .min_by(|a, b| a.tech_time().total_cmp(&b.tech_time()))?;
                (fastest.clone(), BrakeTraceSource::Own)
            }
            None => {
                let rival = coach.rival_run(turn)?;
                if !rival.braked() || rival.window().is_none() {
                    return None;
                }
                (rival, BrakeTraceSource::Reference)
            }
        };
        let band = run.pressure();
        if let Some(hit) = self.cache.get(&turn) {
            if Arc::ptr_eq(&run, &hit.run) && hit.band == band {
                return hit.trace.clone();
            }
        }
        let trace = BrakeTrace::from_run(&run, map, source).map(Arc::new);
        self.cache.insert(
            turn,
            CachedTrace {
                run,
                band,
                trace: trace.clone(),
            },
        );
        trace
    }

    pub fn update<O: CornerCoachOutput>(
        &mut self,
        coach: &mut CornerCoach<O>,
        lap_distance: f32,
        speed: f32,
        brake: f32,
        now: f32,
    ) -> Option<BrakeMeterState> {
        let Some(map) = coach
            .map()
            .filter(|m| !m.provisional && !m.turns.is_empty() && m.track_length > 0.0)
            .cloned()
        else {
            self.reset();
            return None;
        };
        if !self.map.as_ref().is_some_and(|old| Arc::ptr_eq(old, &map)) {
            self.reset();
            self.map = Some(map.clone());
        }
        let mut traces = std::mem::take(&mut self.traces);
        traces.clear();
        for turn in &map.turns {
            if let Some(trace) = self.trace_for(turn.number, &map, coach) {
                traces.push(trace);
            }
        }
        let meter = self.follow(
            &traces,
            &map,
            map.normalize(lap_distance),
            speed,
            brake,
            now,
        );
        self.traces = traces;
        meter
    }
    pub fn follow(
        &mut self,
        traces: &[Arc<BrakeTrace>],
        map: &TrackCornerMap,
        d: f32,
        speed: f32,
        brake: f32,
        now: f32,
    ) -> Option<BrakeMeterState> {
        let brake = brake.clamp(0.0, 1.0);
        let speed = speed.max(0.0);
        let look = (speed * 2.5).max(Self::MIN_LEAD);
        let lead = (speed * 1.2).clamp(Self::MIN_LEAD, 160.0);
        self.next_brake = None;
        let mut ahead = None;
        let mut gap = f32::MAX;
        let mut zone = None;
        let mut x = f32::MAX;
        for t in traces {
            let to = map.forward(d, t.start);
            if to > 0.0 && to <= look && self.next_brake.is_none_or(|(_, g)| to < g) {
                self.next_brake = Some((t.turn, to));
            }
            if to <= lead && to < gap {
                ahead = Some(t);
                gap = to;
            }
            let from = map.forward(t.start, d);
            if self.finished_turn == Some(t.turn) {
                // A backwards jump just beyond release must not score the same zone twice.
                if from <= t.length + Self::TAIL + Self::FINISHED_CLEAR {
                    continue;
                }
                self.finished_turn = None;
            }
            if from <= t.length + Self::TAIL && from < x {
                zone = Some(t);
                x = from;
            }
        }
        if let Some(t) = zone {
            return Some(self.score(t, x, speed, brake));
        }
        if let Some(score) = self.scoring.take() {
            self.finish(score, now);
        }
        if let Some(t) = ahead {
            let same = self.early.is_some_and(|(turn, _)| turn == t.turn);
            if brake >= Self::BRAKE_ON && !same {
                self.early = Some((t.turn, gap));
            } else if brake < Self::BRAKE_ON && same {
                self.early = None;
            }
        }
        if let Some((result, until)) = self.result {
            if now >= until || now < until - Self::RESULT_SECONDS {
                self.result = None;
            } else if gap > Self::MIN_LEAD {
                return Some(BrakeMeterState {
                    pressure: brake,
                    ..result
                });
            }
        }
        let t = ahead?;
        Some(BrakeMeterState {
            phase: BrakeMeterPhase::Approach,
            turn: t.turn,
            source: t.source,
            pressure: brake,
            target: t.peak,
            low: (t.peak - t.tolerance).max(0.0),
            high: (t.peak + t.tolerance).min(1.0),
            next: t.peak,
            progress: (1.0 - gap / lead).clamp(0.0, 1.0),
            score: f32::NAN,
        })
    }

    fn score(&mut self, trace: &BrakeTrace, x: f32, speed: f32, brake: f32) -> BrakeMeterState {
        if self.scoring.as_ref().is_none_or(|s| s.turn != trace.turn) {
            self.result = None;
            let braked = brake >= Self::BRAKE_ON;
            self.scoring = Some(Scoring {
                turn: trace.turn,
                source: trace.source,
                peak: trace.peak,
                early: self
                    .early
                    .take()
                    .filter(|(turn, _)| braked && *turn == trace.turn)
                    .map(|(_, gap)| gap),
                late: None,
                braked,
                frames: 0,
                in_zone: 0,
                attack: Segment::default(),
                bleed: Segment::default(),
            });
        }
        let s = self.scoring.as_mut().unwrap();
        let target = trace.target_at(x.min(trace.length));
        let low = (target - trace.tolerance).max(0.0);
        let high = (target + trace.tolerance).min(1.0);
        s.frames += 1;
        s.in_zone += u32::from(brake >= low && brake <= high);
        if brake >= Self::BRAKE_ON && !s.braked {
            s.braked = true;
            s.late = (x > 0.0).then_some(x);
        }
        if x <= trace.length * 0.35 {
            s.attack.record(brake, low, high);
        } else if x <= trace.length {
            s.bleed.record(brake, low, high);
        }
        BrakeMeterState {
            phase: BrakeMeterPhase::Braking,
            turn: trace.turn,
            source: trace.source,
            pressure: brake,
            target,
            low,
            high,
            next: trace.target_at((x + speed * 0.3).min(trace.length)),
            progress: if trace.length > 0.0 {
                (x / trace.length).clamp(0.0, 1.0)
            } else {
                1.0
            },
            score: s.in_zone as f32 / s.frames as f32,
        }
    }

    fn finish(&mut self, s: Scoring, now: f32) {
        self.finished_turn = Some(s.turn);
        if s.frames < 5 {
            return;
        }
        let score = s.in_zone as f32 / s.frames as f32;
        self.result = Some((
            BrakeMeterState {
                phase: BrakeMeterPhase::Result,
                turn: s.turn,
                source: s.source,
                pressure: 0.0,
                target: 0.0,
                low: 0.0,
                high: 0.0,
                next: 0.0,
                progress: 1.0,
                score,
            },
            now + Self::RESULT_SECONDS,
        ));
        if s.braked {
            self.finished = Some(BrakeZoneResult {
                turn: s.turn,
                source: s.source,
                score,
                early_metres: s.early,
                late_metres: s.late,
                peak_under: s.attack.share(s.attack.under),
                peak_over: s.attack.share(s.attack.over),
                bleed_under: s.bleed.share(s.bleed.under),
                bleed_over: s.bleed.share(s.bleed.over),
                peak: s.peak,
            });
        }
    }
}

#[cfg(test)]
mod tests;
