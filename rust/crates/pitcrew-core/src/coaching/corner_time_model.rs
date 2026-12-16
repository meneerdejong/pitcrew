//! Port of `Coaching/CornerTimeModel.cs`.

use super::shared::FindingKind;

/// What a difference in one corner is worth in time, from 33,150 real corner passes of all PitCrew drivers (pace
/// research of 23 Oct 2026, Docs/RESEARCH-PACE-2026-10-23.md §3.2). Within the same driver and corner, section time
/// went with: the speed at the slowest point, the brake point and the point of full throttle. The cost per unit falls
/// with the speed of the corner: a km/h in a hairpin is worth more than in a fast sweeper.
///
/// Out of sample (driver against the fastest driver) the formula ranks laps at r = 0.88 and has the right scale per
/// corner (slope 1.14). It only covers braking corners and what these three points explain (R² about 0.3 per pass), so
/// Jack says "about".
pub struct CornerTimeModel;

// Band centres (slowest point, km/h) and the seconds per unit there: per km/h at the slowest point, per metre of
// brake point, per metre of full throttle. Bands of the research: below 90, 90-130, 130-170, above 170 km/h.
const KPH: [f32; 4] = [70.0, 110.0, 150.0, 190.0];
const PER_KPH: [f32; 4] = [0.038, 0.026, 0.023, 0.015];
const PER_METRE_BRAKE: [f32; 4] = [0.0027, 0.0017, 0.0018, 0.0011];
const PER_METRE_THROTTLE: [f32; 4] = [0.0034, 0.0025, 0.0013, 0.0008];

impl CornerTimeModel {
    /// Below this a time is not worth saying.
    pub const WORTH: f32 = 0.03;

    /// Seconds per km/h at the slowest point, for a corner whose slowest point is `apex_kph`.
    pub fn seconds_per_kph(apex_kph: f32) -> f32 {
        interp(apex_kph, &PER_KPH)
    }

    /// Seconds per metre that the brake point is earlier (or later and still making the corner).
    pub fn seconds_per_metre_brake(apex_kph: f32) -> f32 {
        interp(apex_kph, &PER_METRE_BRAKE)
    }

    /// Seconds per metre that full throttle comes later.
    pub fn seconds_per_metre_throttle(apex_kph: f32) -> f32 {
        interp(apex_kph, &PER_METRE_THROTTLE)
    }

    /// The time a finding costs, or `None` for a kind the formula does not cover. `apex_kph` is the slowest point of
    /// the pass it is measured against.
    pub fn seconds(kind: FindingKind, value: f32, apex_kph: f32) -> Option<f32> {
        match kind {
            FindingKind::ApexSlow => Some(value * Self::seconds_per_kph(apex_kph)),
            FindingKind::BrakeEarly => Some(value * Self::seconds_per_metre_brake(apex_kph)),
            FindingKind::ThrottleLate | FindingKind::ThrottleTimid => {
                Some(value * Self::seconds_per_metre_throttle(apex_kph))
            }
            _ => None,
        }
    }
}

fn interp(x: f32, ys: &[f32; 4]) -> f32 {
    if x <= KPH[0] {
        return ys[0];
    }
    for i in 1..KPH.len() {
        if x <= KPH[i] {
            let f = (x - KPH[i - 1]) / (KPH[i] - KPH[i - 1]);
            return ys[i - 1] + f * (ys[i] - ys[i - 1]);
        }
    }
    ys[ys.len() - 1]
}

#[cfg(test)]
mod tests {
    use super::*;

    fn close(a: f32, b: f32) -> bool {
        (a - b).abs() < 1e-6
    }

    #[test]
    fn the_cost_per_unit_falls_with_the_speed_of_the_corner() {
        assert_eq!(CornerTimeModel::seconds_per_kph(50.0), 0.038);
        assert_eq!(CornerTimeModel::seconds_per_kph(70.0), 0.038);
        assert!(close(CornerTimeModel::seconds_per_kph(90.0), 0.032));
        assert_eq!(CornerTimeModel::seconds_per_kph(110.0), 0.026);
        assert!(close(CornerTimeModel::seconds_per_kph(170.0), 0.019));
        assert_eq!(CornerTimeModel::seconds_per_kph(250.0), 0.015);
        assert!(close(CornerTimeModel::seconds_per_metre_brake(130.0), 0.00175));
        assert!(close(CornerTimeModel::seconds_per_metre_throttle(130.0), 0.0019));
        // NaN is past every band: the fastest band's value
        assert_eq!(CornerTimeModel::seconds_per_kph(f32::NAN), 0.015);
    }

    #[test]
    fn a_finding_costs_time_only_for_the_kinds_the_formula_covers() {
        assert!(close(CornerTimeModel::seconds(FindingKind::ApexSlow, 5.0, 70.0).unwrap(), 0.19));
        assert!(close(CornerTimeModel::seconds(FindingKind::BrakeEarly, 20.0, 110.0).unwrap(), 0.034));
        assert!(close(CornerTimeModel::seconds(FindingKind::ThrottleLate, 10.0, 150.0).unwrap(), 0.013));
        assert_eq!(
            CornerTimeModel::seconds(FindingKind::ThrottleTimid, 10.0, 150.0),
            CornerTimeModel::seconds(FindingKind::ThrottleLate, 10.0, 150.0)
        );
        assert_eq!(CornerTimeModel::seconds(FindingKind::BrakeLate, 20.0, 110.0), None);
        assert_eq!(CornerTimeModel::seconds(FindingKind::Gear, 1.0, 110.0), None);
    }
}
