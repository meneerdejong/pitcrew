//! Port of `Coaching/BalanceDetector.cs`.

use std::f32::consts::PI;

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum BalanceKind {
    Oversteer,
    Understeer,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum BalancePhase {
    Entry,
    Mid,
    Exit,
}

/// A real balance problem at a spot in the lap: a slide caught with countersteer, or a car that will not turn.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct BalanceEvent {
    pub kind: BalanceKind,
    pub phase: BalancePhase,
    pub lap_distance: f32,
    pub slip_deg: f32,
}

/// Over- and understeer from the way the car rotates against the steering, moment by moment, and neutral steer left
/// alone.
///
/// The old check added up three signals: rear tyres hotter than the fronts, body slip above six degrees, and a yaw
/// rate off from what the lateral grip predicts. On the Alpine at Spa (1 October) the rears always run about eight
/// degrees hotter, so one more signal was enough; a car rotating in balance with five to seven degrees of slip, the
/// steering still in the corner and the throttle coming in (neutral steer, about 390 seconds of the race) was called
/// "The rear is coming around on entry", and La Source, which needs a lot of lock, was called understeer.
///
/// Now:
///  - Oversteer is countersteer: steering against the direction the car rotates, for a quarter of a second, with at
///    least six degrees of slip. Which sign "against" has differs per game, so it is learned from normal cornering
///    first.
///  - Understeer is steering without rotation: the yaw rate per unit of steering (and speed) well below what this car
///    does in normal cornering, for half a second, with little slip. A hairpin needs lock but rotates accordingly:
///    not understeer.
///  - Slip with the steering in the corner and no countersteer is neutral steer: the driver rotates the car on
///    purpose.
#[derive(Debug, Clone)]
pub struct BalanceDetector {
    normal_sum: i32,
    normal_count: i32,
    gain: f32,
    over_for: f32,
    under_for: f32,
    over_latched: bool,
    under_latched: bool,
    neutral_seconds: f32,
}

impl Default for BalanceDetector {
    fn default() -> Self {
        Self::new()
    }
}

impl BalanceDetector {
    pub fn new() -> Self {
        Self {
            normal_sum: 0,
            normal_count: 0,
            gain: f32::NAN,
            over_for: 0.0,
            under_for: 0.0,
            over_latched: false,
            under_latched: false,
            neutral_seconds: 0.0,
        }
    }

    /// Seconds of neutral steer so far (slip without countersteer), for the log.
    pub fn neutral_seconds(&self) -> f32 {
        self.neutral_seconds
    }

    pub fn reset(&mut self) {
        self.over_for = 0.0;
        self.under_for = 0.0;
        self.over_latched = false;
        self.under_latched = false;
    }

    /// `dt`: seconds since the previous sample; `speed`: m/s; `steering`: -1..1; `yaw_rate`: rad/s;
    /// `lateral_velocity`: local velocity across the car (m/s); `forward_velocity`: local velocity along the car
    /// (m/s).
    #[allow(clippy::too_many_arguments)]
    pub fn update(
        &mut self,
        dt: f32,
        speed: f32,
        steering: f32,
        yaw_rate: f32,
        lateral_velocity: f32,
        forward_velocity: f32,
        throttle: f32,
        brake: f32,
        lap_distance: f32,
    ) -> Option<BalanceEvent> {
        if speed < 15.0 || dt <= 0.0 {
            self.over_for = 0.0;
            self.under_for = 0.0;
            return None;
        }
        let dt = dt.min(0.25);

        let slip = if forward_velocity.abs() > 1.0 {
            lateral_velocity.abs().atan2(forward_velocity.abs()) * 180.0 / PI
        } else {
            0.0
        };
        let p = steering * yaw_rate;
        let (steer, yaw) = (steering.abs(), yaw_rate.abs());

        // Normal cornering: which sign steering times yaw has in this game.
        if steer > 0.08 && yaw > 0.15 && slip < 3.0 {
            self.normal_sum += if p > 0.0 { 1 } else { -1 };
            self.normal_count += 1;
        }
        if self.normal_count < 50 {
            return None;
        }
        let normal: f32 = if self.normal_sum >= 0 { 1.0 } else { -1.0 };

        let counter = p * normal < 0.0 && steer >= 0.06 && yaw >= 0.2;
        let with_corner = p * normal > 0.0;
        let gain = if steer >= 0.06 { Some(yaw / (steer * speed)) } else { None };

        // How much this car rotates per unit of steering in normal cornering, learned slowly.
        if let Some(g0) = gain {
            if with_corner && slip < 4.0 && yaw >= 0.1 {
                self.gain = if self.gain.is_nan() { g0 } else { self.gain + 0.01 * (g0 - self.gain) };
            }
        }

        if !counter && slip >= 3.0 && (with_corner || steer < 0.06) {
            self.neutral_seconds += dt;
        }

        self.over_for = if counter { self.over_for + dt } else { (self.over_for - dt).max(0.0) };
        let pushing = with_corner
            && steer >= 0.10
            && gain.is_some_and(|g| !self.gain.is_nan() && g < 0.55 * self.gain)
            && slip < 3.0;
        self.under_for = if pushing { self.under_for + dt } else { (self.under_for - dt).max(0.0) };

        let phase = if brake > 0.1 {
            BalancePhase::Entry
        } else if throttle > 0.3 {
            BalancePhase::Exit
        } else {
            BalancePhase::Mid
        };
        let mut event = None;
        if self.over_for >= 0.25 && slip >= 6.0 && !self.over_latched {
            self.over_latched = true;
            event = Some(BalanceEvent { kind: BalanceKind::Oversteer, phase, lap_distance, slip_deg: slip });
        } else if self.under_for >= 0.5 && !self.under_latched {
            self.under_latched = true;
            event = Some(BalanceEvent { kind: BalanceKind::Understeer, phase, lap_distance, slip_deg: slip });
        }
        if self.over_for == 0.0 {
            self.over_latched = false;
        }
        if self.under_for == 0.0 {
            self.under_latched = false;
        }
        event
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Normal cornering to the left for `seconds`: the detector learns the sign and the car's gain.
    fn corner(d: &mut BalanceDetector, seconds: f32) -> Vec<BalanceEvent> {
        let mut events = Vec::new();
        let mut t = 0.0;
        while t < seconds {
            // 40 m/s, 0.2 of lock, 0.4 rad/s of yaw, one degree of slip
            events.extend(d.update(0.02, 40.0, 0.2, 0.4, 0.7, 40.0, 0.5, 0.0, t * 40.0));
            t += 0.02;
        }
        events
    }

    #[test]
    fn nothing_is_said_before_normal_cornering_is_learned_or_at_low_speed() {
        let mut d = BalanceDetector::new();
        // Countersteer with a lot of slip from the first frame: the sign is not known yet
        for _ in 0..40 {
            assert_eq!(d.update(0.02, 40.0, -0.3, 0.5, 8.0, 39.0, 0.0, 0.0, 100.0), None);
        }
        assert!(corner(&mut d, 2.0).is_empty());
        assert_eq!(d.update(0.02, 10.0, -0.3, 0.5, 3.0, 9.0, 0.0, 0.0, 100.0), None);
        assert_eq!(d.update(0.0, 40.0, -0.3, 0.5, 8.0, 39.0, 0.0, 0.0, 100.0), None);
    }

    #[test]
    fn countersteer_with_slip_for_a_quarter_second_is_oversteer_once() {
        let mut d = BalanceDetector::new();
        corner(&mut d, 2.0);
        let mut events = Vec::new();
        // The car still rotates left (yaw positive), the wheel is turned right: 10 degrees of slip, on the brakes
        for i in 0..40 {
            events.extend(d.update(0.02, 40.0, -0.2, 0.5, 7.0, 39.5, 0.0, 0.5, 500.0 + i as f32));
        }
        assert_eq!(events.len(), 1, "latched until the slide is over");
        let e = events[0];
        assert_eq!((e.kind, e.phase), (BalanceKind::Oversteer, BalancePhase::Entry));
        assert!((e.slip_deg - 10.05).abs() < 0.1, "{}", e.slip_deg);
        // A quarter of a second of 0.02 s frames: the 12th to the 14th, depending on how 0.02 adds up in f32
        assert!((511.0..=513.0).contains(&e.lap_distance), "{}", e.lap_distance);
        // Back to normal long enough, the latch lets go and a second slide is a second event
        corner(&mut d, 1.0);
        let again: Vec<_> =
            (0..40).filter_map(|_| d.update(0.02, 40.0, -0.2, 0.5, 7.0, 39.5, 0.8, 0.0, 900.0)).collect();
        assert_eq!(again.len(), 1);
        assert_eq!(again[0].phase, BalancePhase::Exit);
    }

    #[test]
    fn steering_without_rotation_for_half_a_second_is_understeer() {
        let mut d = BalanceDetector::new();
        corner(&mut d, 3.0);
        // The same lock, a third of the rotation, hardly any slip, neither pedal
        let events: Vec<_> =
            (0..60).filter_map(|i| d.update(0.02, 40.0, 0.2, 0.13, 0.3, 40.0, 0.0, 0.0, i as f32)).collect();
        assert_eq!(events.len(), 1);
        assert_eq!((events[0].kind, events[0].phase), (BalanceKind::Understeer, BalancePhase::Mid));
    }

    #[test]
    fn slip_with_the_steering_in_the_corner_is_neutral_steer_and_no_event() {
        let mut d = BalanceDetector::new();
        corner(&mut d, 2.0);
        assert_eq!(d.neutral_seconds(), 0.0);
        // Six degrees of slip, steering still into the corner, rotating as normal
        let events: Vec<_> =
            (0..100).filter_map(|_| d.update(0.02, 40.0, 0.2, 0.4, 4.2, 39.8, 0.6, 0.0, 0.0)).collect();
        assert!(events.is_empty());
        assert!((d.neutral_seconds() - 2.0).abs() < 0.01, "{}", d.neutral_seconds());
        // A long gap between samples counts for a quarter of a second at most
        d.update(5.0, 40.0, 0.2, 0.4, 4.2, 39.8, 0.6, 0.0, 0.0);
        assert!((d.neutral_seconds() - 2.25).abs() < 0.01);
    }
}
