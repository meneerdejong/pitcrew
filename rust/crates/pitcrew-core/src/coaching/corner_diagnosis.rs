//! Port of `Coaching/CornerDiagnosis.cs`. The kinds of finding ([`FindingKind`]) live in `shared`, where the
//! knowledge layer already used them.

use std::cmp::Ordering;
use std::sync::Arc;

use super::corner_run::CornerRun;
use super::corner_time_model::CornerTimeModel;
use super::session_trace::TraceWindow;
pub use super::shared::FindingKind;
use super::track_corner_map::{TrackCornerMap, TrackTurn};

/// One thing that went differently in a corner than on your best pass. `value` and `reference` are in the unit that
/// belongs to the kind: metres, percent brake/throttle, km/h or a gear. `score`: how big the difference is against
/// what is still normal spread; above 1 it is worth the trouble.
#[derive(Debug, Clone, PartialEq)]
pub struct CornerFinding {
    pub kind: FindingKind,
    pub value: f32,
    pub reference: f32,
    pub score: f32,
    /// What it costs in time by the corner formula (CornerTimeModel), `None` for a kind the formula does not cover.
    pub seconds: Option<f32>,
}

impl CornerFinding {
    pub fn new(kind: FindingKind, value: f32, reference: f32, score: f32) -> Self {
        Self { kind, value, reference, score, seconds: None }
    }
}

/// The brake pressures (0..1) of a corner's quick passes: those within a few hundredths of the best (CornerCoach).
/// The target is their middle; a pressure inside the band, give or take a twentieth, is right. When the quick passes
/// are 20 points or more apart the pressure is not what decides the corner (Barcelona turn 13, 22 November: 30, 56, 59
/// and 55 percent within a hundredth of each other) and Jack leaves it alone.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct PressureBand {
    pub low: f32,
    pub high: f32,
}

impl PressureBand {
    pub const SLACK: f32 = 0.05;

    pub fn new(low: f32, high: f32) -> Self {
        Self { low, high }
    }

    pub fn target(&self) -> f32 {
        (self.low + self.high) / 2.0
    }

    pub fn matters(&self) -> bool {
        self.high - self.low < 0.20
    }

    /// How far a pressure is outside the band (with its slack): negative below, positive above, 0 inside.
    pub fn distance(&self, pressure: f32) -> f32 {
        if pressure < self.low - Self::SLACK {
            pressure - (self.low - Self::SLACK)
        } else if pressure > self.high + Self::SLACK {
            pressure - (self.high + Self::SLACK)
        } else {
            0.0
        }
    }
}

/// What the coach asks in a corner: the targets from your best pass.
#[derive(Debug, Clone)]
pub struct CornerTargets {
    pub turn: TrackTurn,
    pub best: Arc<CornerRun>,
}

impl CornerTargets {
    pub fn brake_point(&self) -> Option<f32> {
        self.best.brake_point
    }

    /// Brake pedal in percent, rounded to 5 - that is how the coach says it.
    pub fn brake_percent(&self) -> i32 {
        let pressure = self.best.pressure().map_or(self.best.peak_brake, |p| p.target());
        ((pressure * 20.0).round_ties_even() * 5.0) as i32
    }

    pub fn turn_in(&self) -> Option<f32> {
        self.best.turn_in
    }

    pub fn throttle_on(&self) -> Option<f32> {
        self.best.throttle_on
    }

    pub fn lift_point(&self) -> Option<f32> {
        self.best.lift_point
    }

    /// Flat out: no braking, no lifting.
    pub fn flat(&self) -> bool {
        !self.best.braked() && self.best.lift_point.is_none() && self.best.throttle_on.is_none()
    }

    /// Linked to the corner before: no brake point of its own, but a turn-in and throttle.
    pub fn linked(&self) -> bool {
        !self.best.braked() && self.best.lift_point.is_none() && self.best.throttle_on.is_some()
    }
}

/// `float.CompareTo`: a NaN sorts before every number.
pub(crate) fn by_value(a: &f32, b: &f32) -> Ordering {
    a.partial_cmp(b).unwrap_or_else(|| b.is_nan().cmp(&a.is_nan()))
}

/// Compares passes of a corner with your best pass and says what went differently, in order of importance.
///
/// Thresholds: what falls within the threshold is plain spread from lap to lap. They scale with the speed, for 10
/// metres at 250 km/h is a seventh of a second, at 80 km/h nearly a half.
///
/// The order at equal size: first the entry (braking, turning in), then the apex, then the throttle. A fault at the
/// entry causes the rest, so it has to go first.
pub struct CornerDiagnosis;

impl CornerDiagnosis {
    /// Earlier braking that keeps the corner is named from this much time on (seconds).
    pub const EARLY_BRAKE_WORTH: f32 = 0.05;

    // The normal lap-to-lap spread of the grip measures (median distance from the median, recorded laps of ACC
    // Zandvoort, AMS2 Laguna Seca and LMU Monza, 26 Oct 2026): cornering at the apex 2-5%, the sag before turn-in
    // about 10%, the exit about 5%.
    pub const GRIP_APEX_PERCENT: f32 = 5.0;
    pub const GRIP_ENTRY_PERCENT: f32 = 12.0;
    pub const GRIP_EXIT_PERCENT: f32 = 6.0;
    /// Within this much of the best pass's apex grip the tyres count as just as loaded (a slower apex is then the
    /// line).
    pub const LINE_TIGHT_GRIP_PERCENT: f32 = 3.0;

    /// Differences between the recent passes and the best, from big to small. Of several passes the median counts:
    /// one outlier does not steer the coach.
    pub fn diagnose(recent: &[&CornerRun], best: &CornerRun, turn: &TrackTurn, map: &TrackCornerMap) -> Vec<CornerFinding> {
        let mut findings: Vec<CornerFinding> = Vec::new();
        if recent.is_empty() {
            return findings;
        }

        let med = |f: &dyn Fn(&CornerRun) -> Option<f32>| -> f32 {
            let mut values: Vec<f32> = recent.iter().filter_map(|r| f(r)).collect();
            values.sort_by(by_value);
            if values.is_empty() {
                return f32::NAN;
            }
            if values.len() % 2 == 1 {
                values[values.len() / 2]
            } else {
                (values[values.len() / 2 - 1] + values[values.len() / 2]) / 2.0
            }
        };

        let most = |f: &dyn Fn(&CornerRun) -> bool| recent.iter().filter(|r| f(r)).count() * 2 > recent.len();

        fn add(findings: &mut Vec<CornerFinding>, kind: FindingKind, value: f32, reference: f32, delta: f32, threshold: f32, weight: f32) {
            let score = delta.abs() / threshold * weight;
            if score >= 1.0 {
                findings.push(CornerFinding::new(kind, value, reference, score));
            }
        }

        let entry_v = best.entry_speed;
        let apex_v = best.min_speed;

        // ── Flat out or a touch off the throttle ──
        if !best.braked() {
            let lap_min = med(&|r| Some(if r.braked() { 0.0 } else { r.min_throttle }));
            if best.lift_point.is_none() && best.throttle_on.is_none() {
                if lap_min < 0.80 {
                    findings.push(CornerFinding::new(FindingKind::LiftInFlat, lap_min * 100.0, 100.0, 2.0));
                }
            } else if best.lift_point.is_some() && (lap_min < best.min_throttle - 0.20 || most(&|r| r.braked())) {
                findings.push(CornerFinding::new(
                    FindingKind::LiftTooMuch,
                    lap_min * 100.0,
                    best.min_throttle * 100.0,
                    1.2 + (best.min_throttle - lap_min),
                ));
            }
        }

        // ── Braking ──
        if let Some(best_bp) = best.brake_point {
            let d_bp = med(&|r| r.brake_point.map(|bp| map.delta(best_bp, bp)));
            let bp_threshold = 8.0f32.max(0.15 * entry_v);
            let d_apex = (med(&|r| Some(r.min_speed)) - apex_v) * 3.6;
            let d_tp = match best.throttle_on {
                Some(bt) => med(&|r| r.throttle_on.map(|t| map.delta(bt, t))),
                None => 0.0,
            };
            let d_exit_kph = (med(&|r| Some(r.exit_speed)) - best.exit_speed) * 3.6;
            let d_straight = if best.straight_length >= 80.0 { med(&|r| Some(r.straight_loss(best))) } else { 0.0 };
            // More than 60 m of difference is not braking earlier but another pattern (braking twice, a dab
            // beforehand): that is not compared.
            if !d_bp.is_nan() && d_bp.abs() <= 60.0 {
                // Earlier braking is only a fault when it costs the corner (slower through the slowest point, later
                // on the throttle, slower out of the corner, or time lost on the straight after it) or is worth a
                // twentieth on its own. Slower drivers brake where the fastest do (median 0 m); the brake point is
                // worth 0.018 s per 10 m, a km/h at the slowest point 0.027 s (pace research, 23 Oct 2026).
                let costs = d_apex < -3.0
                    || (!d_tp.is_nan() && d_tp > 10.0)
                    || (!d_exit_kph.is_nan() && d_exit_kph < -3.0)
                    || (!d_straight.is_nan() && d_straight >= 0.06);
                if d_bp < 0.0
                    && (costs || -d_bp * CornerTimeModel::seconds_per_metre_brake(apex_v * 3.6) >= Self::EARLY_BRAKE_WORTH)
                {
                    add(&mut findings, FindingKind::BrakeEarly, -d_bp, 0.0, d_bp, bp_threshold, 1.0);
                } else if costs {
                    // Braking later is only wrong when it costs the corner or the exit.
                    add(&mut findings, FindingKind::BrakeLate, d_bp, 0.0, d_bp, bp_threshold, 1.0);
                }
            }

            let peak = med(&|r| if r.braked() { Some(r.peak_brake) } else { None });
            if !peak.is_nan() {
                // Against the quick passes' pressures when they are known: Barcelona, 22 November 2026, Jack said
                // "too much brake, 80 percent, aim for 60" at turn 1 while the best pass of the day used 82 and the
                // next ones 86 and 60. Where the quick passes themselves spread wide, the pressure is not what makes
                // the corner: nothing to say.
                if let Some(band) = best.pressure() {
                    let d = band.distance(peak);
                    if band.matters() && d < 0.0 {
                        add(&mut findings, FindingKind::BrakeTooSoft, peak * 100.0, band.target() * 100.0, d, 0.10, 0.9);
                    } else if band.matters() && d > 0.0 {
                        add(&mut findings, FindingKind::BrakeTooHard, peak * 100.0, band.target() * 100.0, d, 0.10, 0.8);
                    }
                } else {
                    let d_peak = peak - best.peak_brake;
                    if d_peak < 0.0 {
                        add(&mut findings, FindingKind::BrakeTooSoft, peak * 100.0, best.peak_brake * 100.0, d_peak, 0.12, 0.9);
                    } else {
                        add(&mut findings, FindingKind::BrakeTooHard, peak * 100.0, best.peak_brake * 100.0, d_peak, 0.12, 0.8);
                    }
                }
            }

            // Braking with the wheel still turned from the corner before (8 October 2026, the track guides).
            let steer_at_brake = |r: &CornerRun| -> f32 {
                let (Some(w), Some(bp)) = (r.window(), r.brake_point) else {
                    return f32::NAN;
                };
                let along = map.forward(map.normalize(w.start_u), bp);
                if along > w.end_u() - w.start_u {
                    return f32::NAN; // the brake point is not in this stretch
                }
                w.steering[w.index_at(w.start_u + along)].abs()
            };
            let best_steer = steer_at_brake(best);
            let steer = med(&|r| Some(steer_at_brake(r)).filter(|s| !s.is_nan()));
            // Steering is a fraction of full lock: on straights at the brake point it is 0-2%, out of a curve onto
            // the brakes 4-12% (Donington's Old Hairpin after Craner: 12% on the best pass too, so not a fault
            // there).
            if !best_steer.is_nan() && !steer.is_nan() && steer >= 0.04 && steer - best_steer >= 0.03 && steer >= 2.0 * best_steer {
                add(
                    &mut findings,
                    FindingKind::BrakeWhileTurning,
                    steer * 100.0,
                    best_steer * 100.0,
                    steer - best_steer,
                    0.025,
                    1.0,
                );
            }

            // Trail braking: how far the brake runs on after turning in.
            if let (Some(b_rel), Some(b_ti)) = (best.brake_release, best.turn_in) {
                let best_trail = map.delta(b_ti, b_rel);
                let trail = med(&|r| match (r.brake_release, r.turn_in) {
                    (Some(rel), Some(ti)) => Some(map.delta(ti, rel)),
                    _ => None,
                });
                if best_trail >= 5.0 && !trail.is_nan() && trail < best_trail {
                    add(
                        &mut findings,
                        FindingKind::ReleaseTooEarly,
                        best_trail - trail,
                        best_trail,
                        best_trail - trail,
                        10.0f32.max(0.1 * entry_v),
                        0.8,
                    );
                }
            }
        }

        // ── Turning in ──
        if let Some(best_ti) = best.turn_in {
            let d_ti = med(&|r| r.turn_in.map(|ti| map.delta(best_ti, ti)));
            let ti_threshold = 6.0f32.max(0.12 * (apex_v + entry_v) / 2.0);
            // Tens of metres of difference is not turning in later but another line or a fault of measurement
            // (steering built up differently): not named.
            if !d_ti.is_nan() && d_ti.abs() <= 40.0 {
                if d_ti < 0.0 {
                    add(&mut findings, FindingKind::TurnInEarly, -d_ti, 0.0, d_ti, ti_threshold, 0.9);
                } else {
                    add(&mut findings, FindingKind::TurnInLate, d_ti, 0.0, d_ti, ti_threshold, 0.9);
                }
            }
        }

        // ── Speed through the apex ──
        if best.braked() || best.lift_point.is_some() || best.throttle_on.is_some() {
            let d_apex_kph = (med(&|r| Some(r.min_speed)) - apex_v) * 3.6;
            let apex_threshold = 3.0f32.max(apex_v * 3.6 * 0.03);
            if d_apex_kph < 0.0 {
                add(&mut findings, FindingKind::ApexSlow, -d_apex_kph, apex_v * 3.6, d_apex_kph, apex_threshold, 1.0);
            } else {
                add(&mut findings, FindingKind::ApexFast, d_apex_kph, apex_v * 3.6, d_apex_kph, apex_threshold, 0.7);
            }
        }

        // ── Throttle ──
        if let Some(best_tp) = best.throttle_on {
            let d_tp = med(&|r| r.throttle_on.map(|tp| map.delta(best_tp, tp)));
            let tp_threshold = 8.0f32.max(0.15 * apex_v);
            let lifts_after = most(&|r| r.throttle_lifted) && !best.throttle_lifted;
            if lifts_after {
                findings.push(CornerFinding::new(FindingKind::ThrottleEarly, if d_tp.is_nan() { 0.0 } else { -d_tp }, 0.0, 1.3));
            } else if !d_tp.is_nan() && d_tp > 0.0 && d_tp <= 60.0 {
                add(&mut findings, FindingKind::ThrottleLate, d_tp, 0.0, d_tp, tp_threshold, 0.9);
            }

            if let (Some(best_ft), false) = (best.full_throttle, lifts_after) {
                let d_ft = med(&|r| r.full_throttle.map(|ft| map.delta(best_ft, ft)));
                let d_on = if d_tp.is_nan() { 0.0 } else { d_tp };
                if !d_ft.is_nan() && d_ft - 0.0f32.max(d_on) > 0.0 {
                    add(
                        &mut findings,
                        FindingKind::ThrottleTimid,
                        d_ft - 0.0f32.max(d_on),
                        0.0,
                        d_ft - 0.0f32.max(d_on),
                        20.0,
                        0.7,
                    );
                }
            }
        }

        // ── Line ──
        if best.window().is_some() {
            let entry = Self::line_offsets(recent, best, best.turn_in.unwrap_or(turn.start), turn, map);
            let apex = Self::line_offsets(recent, best, best.apex_point, turn, map);
            let exit = Self::line_offsets(recent, best, turn.end, turn, map);
            if !entry.is_nan() && entry < 0.0 {
                add(&mut findings, FindingKind::LineEntryInside, -entry, 0.0, entry, 1.2, 0.7);
            }
            if !apex.is_nan() && apex > 0.0 {
                add(&mut findings, FindingKind::LineApexWide, apex, 0.0, apex, 1.2, 0.8);
            }
            if !exit.is_nan() {
                if exit < 0.0 {
                    add(&mut findings, FindingKind::LineExitInside, -exit, 0.0, exit, 1.5, 0.6);
                } else {
                    add(&mut findings, FindingKind::LineExitWide, exit, 0.0, exit, 2.0, 0.5);
                }
            }
        }

        // ── Grip: what the tyres did, against the best pass (the car's own accelerations; banking and downforce
        //    cancel out) ──
        let med_grip = |f: &dyn Fn(&CornerRun) -> f32| med(&|r| Some(f(r)).filter(|v| !v.is_nan()));
        let grip_corner = best.braked() || best.lift_point.is_some() || best.throttle_on.is_some();
        if grip_corner && !best.apex_lat.is_nan() && best.apex_lat > 0.0 {
            let lat = med_grip(&|r| r.apex_lat);
            let d_kph = (med(&|r| Some(r.min_speed)) - apex_v) * 3.6;
            let slow = 2.0f32.max(apex_v * 3.6 * 0.02);
            if !lat.is_nan() && d_kph <= -slow {
                let less = (best.apex_lat - lat) / best.apex_lat * 100.0;
                if less > 0.0 {
                    add(&mut findings, FindingKind::GripLeftApex, less, 0.0, less, Self::GRIP_APEX_PERCENT, 0.9);
                }
                // Just as much grip and still slower: a tighter arc. v²/a, so the radius says it without the track
                // edges.
                let radius = med_grip(&|r| r.apex_radius);
                if less <= Self::LINE_TIGHT_GRIP_PERCENT
                    && !radius.is_nan()
                    && !best.apex_radius.is_nan()
                    && best.apex_radius - radius >= 2.0f32.max(best.apex_radius * 0.08)
                {
                    add(
                        &mut findings,
                        FindingKind::LineTight,
                        best.apex_radius - radius,
                        best.apex_radius,
                        (best.apex_radius - radius) / best.apex_radius * 100.0,
                        10.0,
                        0.8,
                    );
                }
            }
        }
        if best.braked() && !best.transition_grip.is_nan() && best.transition_grip > 0.0 {
            let transition = med_grip(&|r| r.transition_grip);
            let less = (best.transition_grip - transition) / best.transition_grip * 100.0;
            if !less.is_nan() && less > 0.0 {
                add(&mut findings, FindingKind::GripUnusedEntry, less, 0.0, less, Self::GRIP_ENTRY_PERCENT, 0.8);
            }
        }
        if best.throttle_on.is_some() && !best.exit_grip.is_nan() && best.exit_grip > 0.0 {
            let exit_grip = med_grip(&|r| r.exit_grip);
            let less = (best.exit_grip - exit_grip) / best.exit_grip * 100.0;
            if !less.is_nan() && less > 0.0 {
                add(&mut findings, FindingKind::GripUnusedExit, less, 0.0, less, Self::GRIP_EXIT_PERCENT, 0.7);
            }
        }

        // ── Gear at the apex ──
        if best.apex_gear > 0 {
            let gears: Vec<i32> = recent.iter().filter(|r| r.apex_gear > 0).map(|r| r.apex_gear).collect();
            if !gears.is_empty() {
                // The gear used most; of two used as often, the one seen first
                let mut groups: Vec<(i32, usize)> = Vec::new();
                for &g in &gears {
                    match groups.iter_mut().find(|x| x.0 == g) {
                        Some(group) => group.1 += 1,
                        None => groups.push((g, 1)),
                    }
                }
                let mut mode = groups[0];
                for &group in &groups[1..] {
                    if group.1 > mode.1 {
                        mode = group;
                    }
                }
                let mode = mode.0;
                if mode != best.apex_gear && gears.iter().filter(|&&g| g == best.apex_gear).count() * 2 < gears.len() {
                    findings.push(CornerFinding::new(FindingKind::Gear, mode as f32, best.apex_gear as f32, 1.0));
                }
            }
        }

        // ── Exit: the consequence, only when there is nothing else ──
        let d_exit = (med(&|r| Some(r.exit_speed)) - best.exit_speed) * 3.6;
        if !d_exit.is_nan() && d_exit < 0.0 {
            add(&mut findings, FindingKind::ExitSlow, -d_exit, best.exit_speed * 3.6, d_exit, 3.0, 0.4);
        }

        let mut ordered: Vec<CornerFinding> = findings
            .into_iter()
            .map(|f| match CornerTimeModel::seconds(f.kind, f.value, apex_v * 3.6) {
                Some(s) => CornerFinding { seconds: Some(s), ..f },
                None => f,
            })
            .collect();
        ordered.sort_by(|a, b| by_value(&b.score, &a.score).then((a.kind as i32).cmp(&(b.kind as i32))));
        Self::grip_after_partner(&mut ordered, |f| f);
        ordered
    }

    /// What the tyres say explains a fault the driver can act on (km/h, metres, pedal): it goes right after that
    /// fault, not before it. Alone it stays where it is. In place.
    pub fn grip_after_partner<T: Clone + PartialEq>(list: &mut Vec<T>, finding: impl Fn(&T) -> &CornerFinding) {
        let grips: Vec<T> = list.iter().filter(|x| !Self::grip_partners(finding(x).kind).is_empty()).cloned().collect();
        for grip in grips {
            let partners = Self::grip_partners(finding(&grip).kind);
            let partner = list.iter().position(|x| partners.contains(&finding(x).kind));
            let at = list.iter().position(|x| *x == grip);
            if let (Some(partner), Some(at)) = (partner, at) {
                if partner > at {
                    let moved = list.remove(at);
                    list.insert(partner, moved);
                }
            }
        }
    }

    /// The faults a grip finding explains: a slower apex with grip to spare (commitment) or at the same grip (the
    /// line), braking that ends before the car turns, an exit that leaves grip unused. Empty for a finding that is
    /// not about grip.
    pub fn grip_partners(grip: FindingKind) -> &'static [FindingKind] {
        match grip {
            FindingKind::GripLeftApex | FindingKind::LineTight => {
                &[FindingKind::ApexSlow, FindingKind::TurnInEarly, FindingKind::TurnInLate, FindingKind::LineApexWide]
            }
            FindingKind::GripUnusedEntry => &[FindingKind::ReleaseTooEarly, FindingKind::BrakeTooSoft, FindingKind::BrakeEarly],
            FindingKind::GripUnusedExit => {
                &[FindingKind::ExitSlow, FindingKind::ThrottleLate, FindingKind::ThrottleTimid, FindingKind::LineExitInside]
            }
            _ => &[],
        }
    }

    /// How far the recent passes lie from the line of the best at place `at`, in metres. Positive = towards the
    /// outside of the corner. NaN when it can not be measured.
    pub fn line_offsets(recent: &[&CornerRun], best: &CornerRun, at: f32, turn: &TrackTurn, map: &TrackCornerMap) -> f32 {
        let mut values: Vec<f32> = recent.iter().filter_map(|r| Self::line_offset(r, best, at, turn, map)).collect();
        if values.is_empty() {
            return f32::NAN;
        }
        values.sort_by(by_value);
        values[values.len() / 2]
    }

    pub fn line_offset(run: &CornerRun, best: &CornerRun, at: f32, turn: &TrackTurn, map: &TrackCornerMap) -> Option<f32> {
        let (w, bw) = (run.window()?, best.window()?);
        if !w.has_positions() || !bw.has_positions() {
            return None;
        }

        let i = try_index(&w, at, map)?;
        let j = try_index(&bw, at, map)?;
        let (j0, j1) = (j.saturating_sub(3), (bw.count() - 1).min(j + 3));
        if j1 <= j0 {
            return None;
        }

        let (mut hx, mut hz) = (bw.x[j1] - bw.x[j0], bw.z[j1] - bw.z[j0]);
        let len = (hx * hx + hz * hz).sqrt();
        if len < 1.0 {
            return None;
        }
        hx /= len;
        hz /= len;

        let (dx, dz) = (w.x[i] - bw.x[j], w.z[i] - bw.z[j]);
        let cross = hx * dz - hz * dx; // > 0: left of the line of the best pass

        // The same sign as the turning of the corner: then "left" lies inside or outside.
        let outside = -cross * turn_sign(&bw, j, turn);
        if outside.abs() > 12.0 {
            return None; // no sensible comparison any more
        }
        Some(outside)
    }
}

/// +1 when the heading in this coordinate system turns "left" (positive cross product).
fn turn_sign(w: &TraceWindow, j: usize, turn: &TrackTurn) -> f32 {
    let (a, m, b) = (j.saturating_sub(10), j, (w.count() - 1).min(j + 10));
    let (ax, az) = (w.x[m] - w.x[a], w.z[m] - w.z[a]);
    let (bx, bz) = (w.x[b] - w.x[m], w.z[b] - w.z[m]);
    let c = ax * bz - az * bx;
    if c.abs() < 1e-3 {
        return if turn.left { 1.0 } else { -1.0 };
    }
    if c > 0.0 {
        1.0
    } else {
        -1.0
    }
}

/// The index of a lap distance in the window, `None` when the window does not hold it.
fn try_index(w: &TraceWindow, lap_distance: f32, map: &TrackCornerMap) -> Option<usize> {
    let start_d = map.normalize(w.start_u);
    let u = w.start_u + map.forward(start_d, lap_distance);
    w.contains(u).then(|| w.index_at(u))
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::coaching::corner_run::testing::{map, pass, turn, PassSpec};
    use crate::coaching::corner_run::Slot;
    use crate::coaching::skill_ladder::{SkillLadder, SkillRung};

    fn diagnose(recent: &CornerRun, best: &CornerRun) -> Vec<CornerFinding> {
        CornerDiagnosis::diagnose(&[recent, recent, recent], best, &turn(), &map())
    }
    fn has(f: &[CornerFinding], k: FindingKind) -> bool {
        f.iter().any(|x| x.kind == k)
    }
    fn at(f: &[CornerFinding], k: FindingKind) -> Option<usize> {
        f.iter().position(|x| x.kind == k)
    }
    fn kinds(f: &[CornerFinding]) -> String {
        f.iter().map(|x| format!("{:?} {:.0} ({:.1})", x.kind, x.value, x.score)).collect::<Vec<_>>().join(", ")
    }
    fn grip(f: &[CornerFinding]) -> bool {
        f.iter().any(|x| {
            matches!(
                x.kind,
                FindingKind::GripLeftApex | FindingKind::GripUnusedEntry | FindingKind::GripUnusedExit | FindingKind::LineTight
            )
        })
    }

    /// The Jack part of the C# `tools/grip-test`, check for check.
    #[test]
    fn the_grip_test_findings_of_the_csharp_tool() {
        let blend = pass(PassSpec::new(25.0, 18.0));

        let coast = pass(PassSpec { coast: true, ..PassSpec::new(25.0, 18.0) });
        let coasting = diagnose(&coast, &blend);
        let entry = coasting.iter().find(|x| x.kind == FindingKind::GripUnusedEntry);
        assert!(entry.is_some_and(|e| e.value > 60.0), "coasting is GripUnusedEntry, most of the grip gone: {}", kinds(&coasting));

        let timid = pass(PassSpec::new(23.0, 16.0));
        let timid_findings = diagnose(&timid, &blend);
        assert!(
            has(&timid_findings, FindingKind::GripLeftApex) && !has(&timid_findings, FindingKind::LineTight),
            "a slower apex with less cornering is grip left at the apex: {}",
            kinds(&timid_findings)
        );
        let slow_at = at(&timid_findings, FindingKind::ApexSlow).expect("the slower apex is named");
        assert_eq!(
            at(&timid_findings, FindingKind::GripLeftApex),
            Some(slow_at + 1),
            "the grip finding comes right after the slower apex it explains: {}",
            kinds(&timid_findings)
        );
        let left = timid_findings.iter().find(|x| x.kind == FindingKind::GripLeftApex).unwrap();
        assert!(left.value > 8.0 && left.value < 15.0, "{}", left.value);
        assert!(timid_findings[slow_at].seconds.is_some(), "the corner formula prices a slower apex");

        let tight = pass(PassSpec::new(21.0, 18.0));
        let tight_findings = diagnose(&tight, &blend);
        assert!(
            has(&tight_findings, FindingKind::LineTight) && !has(&tight_findings, FindingKind::GripLeftApex),
            "a slower apex at the same grip is a tighter line, not grip left: {}",
            kinds(&tight_findings)
        );
        let line = tight_findings.iter().find(|x| x.kind == FindingKind::LineTight).unwrap();
        assert!(line.value > 8.0, "the tighter line in metres of radius: {}", line.value);

        let lazy_exit = pass(PassSpec { exit_scale: 0.8, ..PassSpec::new(25.0, 18.0) });
        let exit_findings = diagnose(&lazy_exit, &blend);
        assert!(has(&exit_findings, FindingKind::GripUnusedExit), "a softer exit is grip unused on the exit: {}", kinds(&exit_findings));

        let same = diagnose(&pass(PassSpec::new(25.0, 18.0)), &blend);
        assert!(!grip(&same), "the same pass again has no grip findings: {}", kinds(&same));

        let blind = diagnose(&pass(PassSpec { no_accel: true, ..PassSpec::new(23.0, 16.0) }), &blend);
        assert!(
            has(&blind, FindingKind::ApexSlow) && !has(&blind, FindingKind::GripLeftApex) && !has(&blind, FindingKind::LineTight),
            "without accelerations the slower apex but no grip: {}",
            kinds(&blind)
        );
        assert_eq!(SkillLadder::rung_of(FindingKind::GripLeftApex), SkillRung::Rotation);
        assert_eq!(SkillLadder::rung_of(FindingKind::GripUnusedEntry), SkillRung::TrailBraking);
        assert_eq!(SkillLadder::rung_of(FindingKind::LineTight), SkillRung::Line);

        let late = pass(PassSpec { exit_scale: 0.7, brake_at: 396.0, ..PassSpec::new(25.0, 18.0) });
        let late_findings = diagnose(&late, &blend);
        assert!(
            late.straight_loss(&blend) >= 0.06 && has(&late_findings, FindingKind::BrakeLate),
            "late braking that keeps apex speed but hurts the exit and the straight is BrakeLate: {}",
            kinds(&late_findings)
        );
    }

    #[test]
    fn nothing_to_compare_gives_nothing() {
        let blend = pass(PassSpec::new(25.0, 18.0));
        assert!(CornerDiagnosis::diagnose(&[], &blend, &turn(), &map()).is_empty());
    }

    #[test]
    fn brake_pressure_is_held_against_the_band_of_the_quick_passes() {
        let band = PressureBand::new(0.60, 0.70);
        assert!((band.target() - 0.65).abs() < 1e-6 && band.matters());
        assert_eq!(band.distance(0.62), 0.0);
        assert_eq!(band.distance(0.74), 0.0);
        assert!((band.distance(0.85) - 0.10).abs() < 1e-6);
        assert!((band.distance(0.40) + 0.15).abs() < 1e-6);
        assert!(!PressureBand::new(0.60, 0.82).matters(), "20 points apart: the pressure does not decide the corner");

        let best = pass(PassSpec::new(25.0, 18.0));
        let soft = CornerRun { peak_brake: 0.5, ..best.clone() };
        // Without a band: against the best's own pressure (100 percent here)
        let plain = diagnose(&soft, &best);
        let finding = plain.iter().find(|x| x.kind == FindingKind::BrakeTooSoft).expect("half the pressure is too soft");
        assert_eq!((finding.value, finding.reference), (50.0, 100.0));
        // With a band that holds 50 percent: nothing about the pressure
        let wide = CornerRun { pressure: Slot::new(Some(PressureBand::new(0.50, 0.66))), ..best.clone() };
        assert!(!has(&diagnose(&soft, &wide), FindingKind::BrakeTooSoft));
        // A band the quick passes spread wide in: left alone whatever the pressure
        let spread = CornerRun { pressure: Slot::new(Some(PressureBand::new(0.70, 1.0))), ..best.clone() };
        assert!(!has(&diagnose(&soft, &spread), FindingKind::BrakeTooSoft));

        let targets = CornerTargets { turn: turn(), best: Arc::new(wide) };
        assert_eq!(targets.brake_percent(), 60, "the middle of the band (58 percent), rounded to five");
        assert!(!targets.flat() && !targets.linked() && targets.brake_point() == Some(380.0));
    }

    #[test]
    fn a_different_gear_most_of_the_time_is_a_finding() {
        let best = pass(PassSpec::new(25.0, 18.0));
        let second = CornerRun { apex_gear: 2, ..best.clone() };
        let found = CornerDiagnosis::diagnose(&[&second, &second, &best], &best, &turn(), &map());
        let gear = found.iter().find(|x| x.kind == FindingKind::Gear).expect("second gear two times of three");
        assert_eq!((gear.value, gear.reference, gear.score), (2.0, 3.0, 1.0));
        let found = CornerDiagnosis::diagnose(&[&second, &best], &best, &turn(), &map());
        assert!(!has(&found, FindingKind::Gear), "half the passes in the best's gear: no finding");
    }

    #[test]
    fn the_line_is_measured_across_the_line_of_the_best_pass() {
        // Both passes drive a left-hand arc of 100 m radius; the recent one two metres further out
        let arc = |radius: f32| {
            let best = pass(PassSpec::new(25.0, 18.0));
            let mut w = (*best.window().unwrap()).clone();
            for i in 0..w.count() {
                let angle = (w.u_at(i) - 100.0) / 100.0;
                w.x[i] = radius * angle.cos();
                w.z[i] = radius * angle.sin();
            }
            CornerRun { window: Slot::new(Some(Arc::new(w))), ..best }
        };
        let (best, outside) = (arc(100.0), arc(102.0));
        let offset = CornerDiagnosis::line_offset(&outside, &best, 560.0, &turn(), &map()).expect("both have positions");
        assert!((offset - 2.0).abs() < 0.2, "{offset}");
        let inside = CornerDiagnosis::line_offset(&best, &outside, 560.0, &turn(), &map()).unwrap();
        assert!((inside + 2.0).abs() < 0.2, "{inside}");
        assert!(CornerDiagnosis::line_offset(&arc(130.0), &best, 560.0, &turn(), &map()).is_none(), "more than 12 m is no comparison");
        let flat = pass(PassSpec::new(25.0, 18.0));
        assert!(CornerDiagnosis::line_offset(&flat, &best, 560.0, &turn(), &map()).is_none(), "no positions, no line");
        assert!(CornerDiagnosis::line_offsets(&[&flat], &best, 560.0, &turn(), &map()).is_nan());
    }

    #[test]
    fn a_grip_finding_moves_behind_the_fault_it_explains() {
        let f = |kind| CornerFinding::new(kind, 1.0, 0.0, 1.0);
        let mut list = vec![f(FindingKind::GripUnusedExit), f(FindingKind::BrakeLate), f(FindingKind::ExitSlow), f(FindingKind::Gear)];
        CornerDiagnosis::grip_after_partner(&mut list, |x| x);
        let order: Vec<FindingKind> = list.iter().map(|x| x.kind).collect();
        assert_eq!(order, [FindingKind::BrakeLate, FindingKind::ExitSlow, FindingKind::GripUnusedExit, FindingKind::Gear]);
        // Alone, or already behind its partner: it stays
        let mut alone = vec![f(FindingKind::GripLeftApex), f(FindingKind::BrakeLate)];
        CornerDiagnosis::grip_after_partner(&mut alone, |x| x);
        assert_eq!(alone[0].kind, FindingKind::GripLeftApex);
        assert!(CornerDiagnosis::grip_partners(FindingKind::BrakeLate).is_empty());
    }
}
