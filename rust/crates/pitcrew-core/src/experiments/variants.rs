//! Port of `Experiments/ExperimentVariants.cs`.

use crate::coaching::{CornerRun, TrackCornerMap};

/// Which variant of a proef a pass or a lap was: from what the driver did, not from what they were asked, so a pass
/// that was neither one nor the other clearly does not count. Corner variants compare a pass with what the driver
/// normally does in that corner (the reference: a median over their clean passes), because every corner and every car
/// is different. The ids are the ones the proef definitions use (Docs/experiments).
pub struct ExperimentVariants;

impl ExperimentVariants {
    pub const STRAIGHT: &'static str = "straight";
    pub const TRAIL: &'static str = "trail";
    /// Still on the brake this far past the turn-in (metres): trail braking.
    pub const TRAIL_PAST_TURN_IN: f32 = 10.0;

    /// Braking done before the car turns in (straight) or carried past the turn-in (trail). `None` otherwise.
    pub fn brake_style(run: &CornerRun, map: &TrackCornerMap) -> Option<&'static str> {
        let (true, Some(release), Some(turn_in)) = (run.braked(), run.brake_release, run.turn_in) else {
            return None;
        };
        let past = map.delta(turn_in, release);
        if past >= Self::TRAIL_PAST_TURN_IN {
            return Some(Self::TRAIL);
        }
        if past <= 0.0 {
            return Some(Self::STRAIGHT);
        }
        None
    }

    pub const NORMAL: &'static str = "normal";
    pub const FASTER: &'static str = "faster";
    /// This much over the usual speed at the slowest point (km/h) is the "faster" variant.
    pub const APEX_FASTER_KPH: f32 = 3.0;
    /// Within this much of the usual speed (km/h) is the "normal" variant.
    pub const APEX_NORMAL_KPH: f32 = 1.0;

    /// The speed at the slowest point against the usual one. `None` in between.
    pub fn apex_speed(run: &CornerRun, usual_kph: f32) -> Option<&'static str> {
        let d = run.min_speed_kph() - usual_kph;
        if d >= Self::APEX_FASTER_KPH {
            return Some(Self::FASTER);
        }
        if d.abs() <= Self::APEX_NORMAL_KPH {
            return Some(Self::NORMAL);
        }
        None
    }

    pub const EARLY: &'static str = "early";
    pub const LATE: &'static str = "late";
    /// This much earlier or later than usual (metres) is a different throttle point.
    pub const THROTTLE_SHIFT_METRES: f32 = 10.0;

    /// Where the throttle comes on, from the slowest point (metres, negative before it). `None` without a throttle
    /// point.
    pub fn throttle_from_apex(run: &CornerRun, map: &TrackCornerMap) -> Option<f32> {
        run.throttle_on.map(|on| map.delta(run.apex_point, on))
    }

    /// On the throttle earlier or later than usual (`usual_metres` from the apex). `None` in between.
    pub fn throttle_timing(run: &CornerRun, map: &TrackCornerMap, usual_metres: f32) -> Option<&'static str> {
        let at = Self::throttle_from_apex(run, map)?;
        let d = at - usual_metres;
        if d <= -Self::THROTTLE_SHIFT_METRES {
            return Some(Self::EARLY);
        }
        if d >= Self::THROTTLE_SHIFT_METRES {
            return Some(Self::LATE);
        }
        None
    }

    pub const BASE: &'static str = "base";
    pub const FORWARD: &'static str = "forward";
    pub const REARWARD: &'static str = "rearward";
    /// A brake bias this much (share of the front, 0..1) off the base setting is a variant; a proef asks for 2%.
    pub const BIAS_STEP: f32 = 0.015;
    /// Within this much of the base the lap is on the base setting.
    pub const BIAS_SAME: f32 = 0.004;

    /// The brake bias of a lap (the front share the game reports) against the driver's base setting. `None` in
    /// between.
    pub fn brake_bias(lap_bias: f32, base_bias: f32) -> Option<&'static str> {
        if !(lap_bias > 0.0) || !(base_bias > 0.0) {
            return None;
        }
        let d = lap_bias - base_bias;
        if d >= Self::BIAS_STEP {
            return Some(Self::FORWARD);
        }
        if d <= -Self::BIAS_STEP {
            return Some(Self::REARWARD);
        }
        if d.abs() <= Self::BIAS_SAME {
            return Some(Self::BASE);
        }
        None
    }

    pub const COLD: &'static str = "cold";
    pub const WARM: &'static str = "warm";
    /// Laps on new or cold tyres after leaving the pits, counting the first full lap as 1.
    pub const COLD_LAPS: i32 = 2;
    /// From this lap after leaving the pits the tyres count as warm.
    pub const WARM_FROM: i32 = 4;

    /// A lap on cold tyres (the first after the pits) or warm ones. `None` for the laps in between.
    pub fn tyre_warmth(lap_since_pits: i32) -> Option<&'static str> {
        if (1..=Self::COLD_LAPS).contains(&lap_since_pits) {
            Some(Self::COLD)
        } else if lap_since_pits >= Self::WARM_FROM {
            Some(Self::WARM)
        } else {
            None
        }
    }
}

/// The measures a proef can compare, by the id the definitions use. NaN when the pass does not have it.
pub struct ExperimentMeasures;

impl ExperimentMeasures {
    pub const IDS: [&'static str; 9] = [
        "tech_time",
        "corner_time",
        "min_speed",
        "exit_speed",
        "entry_speed",
        "peak_decel",
        "transition_grip",
        "apex_grip",
        "exit_grip",
    ];

    /// For each measure whether more is better (a higher speed) or worse (a longer time).
    pub fn higher_is_better(id: &str) -> bool {
        !matches!(id, "tech_time" | "corner_time")
    }

    pub fn value(id: &str, run: &CornerRun) -> f32 {
        match id {
            "tech_time" => run.tech_time(),
            "corner_time" => run.corner_time,
            "min_speed" => run.min_speed_kph(),
            "exit_speed" => run.exit_speed * 3.6,
            "entry_speed" => run.entry_speed * 3.6,
            "peak_decel" => run.peak_decel,
            "transition_grip" => run.transition_grip,
            "apex_grip" => run.apex_lat,
            "exit_grip" => run.exit_grip,
            _ => f32::NAN,
        }
    }

    /// The unit a measure is shown in.
    pub fn unit(id: &str) -> &'static str {
        match id {
            "tech_time" | "corner_time" => "s",
            "min_speed" | "exit_speed" | "entry_speed" => "km/h",
            _ => "m/s²",
        }
    }
}

#[cfg(test)]
mod tests {
    //! The variant checks of the C# `tools/experiment-sim --check`, with its own expectations.
    use super::*;

    type V = ExperimentVariants;

    fn map() -> TrackCornerMap {
        TrackCornerMap { track_length: 3000.0, ..Default::default() }
    }

    #[test]
    fn brake_bias_against_the_base_setting() {
        assert_eq!(V::brake_bias(0.58, 0.56), Some(V::FORWARD), "2% forward");
        assert_eq!(V::brake_bias(0.54, 0.56), Some(V::REARWARD));
        assert_eq!(V::brake_bias(0.563, 0.56), Some(V::BASE), "0.3% off is the base");
        assert_eq!(V::brake_bias(0.57, 0.56), None, "1% off is neither");
        assert_eq!(V::brake_bias(0.0, 0.56), None);
        assert_eq!(V::brake_bias(0.56, f32::NAN), None);
    }

    #[test]
    fn apex_speed_against_the_usual() {
        let at = |kph: f32| CornerRun { min_speed: kph / 3.6, ..Default::default() };
        assert_eq!(V::apex_speed(&at(83.5), 80.0), Some(V::FASTER), "3 km/h faster");
        assert_eq!(V::apex_speed(&at(82.0), 80.0), None, "2 km/h faster is neither");
        assert_eq!(V::apex_speed(&at(80.5), 80.0), Some(V::NORMAL));
        assert_eq!(V::apex_speed(&at(77.0), 80.0), None);
    }

    #[test]
    fn tyres_are_cold_for_two_laps_after_the_pits() {
        assert_eq!((V::tyre_warmth(1), V::tyre_warmth(2)), (Some("cold"), Some("cold")));
        assert_eq!((V::tyre_warmth(3), V::tyre_warmth(4), V::tyre_warmth(0)), (None, Some("warm"), None));
    }

    #[test]
    fn brake_style_from_where_the_brake_comes_off() {
        let pass = |brake_point: f32, turn_in: f32, release: f32| CornerRun {
            brake_point: Some(brake_point),
            turn_in: Some(turn_in),
            brake_release: Some(release),
            ..Default::default()
        };
        let map = map();
        assert_eq!(V::brake_style(&pass(400.0, 500.0, 515.0), &map), Some(V::TRAIL), "released 15 m after turn-in");
        assert_eq!(V::brake_style(&pass(400.0, 500.0, 490.0), &map), Some(V::STRAIGHT), "released before turn-in");
        assert_eq!(V::brake_style(&pass(400.0, 500.0, 505.0), &map), None, "released 5 m after turn-in is neither");
        assert_eq!(V::brake_style(&pass(2900.0, 2995.0, 7.0), &map), Some(V::TRAIL), "over the line: 12 m past a turn-in 5 m before it");
        // A pass without braking, without a release or without a turn-in is neither
        assert_eq!(V::brake_style(&CornerRun { brake_point: None, ..pass(0.0, 500.0, 515.0) }, &map), None);
        assert_eq!(V::brake_style(&CornerRun { brake_release: None, ..pass(400.0, 500.0, 0.0) }, &map), None);
        assert_eq!(V::brake_style(&CornerRun { turn_in: None, ..pass(400.0, 0.0, 515.0) }, &map), None);
    }

    #[test]
    fn throttle_against_the_usual_point() {
        let on = |apex: f32, throttle: f32| CornerRun { apex_point: apex, throttle_on: Some(throttle), ..Default::default() };
        let map = map();
        assert_eq!(V::throttle_from_apex(&on(600.0, 598.0), &map), Some(-2.0));
        assert_eq!(V::throttle_timing(&on(600.0, 598.0), &map, 10.0), Some(V::EARLY), "12 m earlier than usual");
        assert_eq!(V::throttle_timing(&on(600.0, 620.0), &map, 10.0), Some(V::LATE));
        assert_eq!(V::throttle_timing(&on(600.0, 612.0), &map, 10.0), None);
        assert_eq!(V::throttle_timing(&CornerRun { apex_point: 600.0, ..Default::default() }, &map, 10.0), None);
    }

    #[test]
    fn measures_by_their_id() {
        let run = CornerRun {
            corner_time: 4.0,
            exit_time: 1.5,
            min_speed: 20.0,
            exit_speed: 30.0,
            entry_speed: 50.0,
            peak_decel: 14.0,
            transition_grip: 11.0,
            apex_lat: 17.0,
            exit_grip: 9.0,
            ..Default::default()
        };
        let values: Vec<f32> = ExperimentMeasures::IDS.iter().map(|id| ExperimentMeasures::value(id, &run)).collect();
        assert_eq!(values, [5.5, 4.0, 72.0, 30.0 * 3.6, 180.0, 14.0, 11.0, 17.0, 9.0]);
        assert!(ExperimentMeasures::value("brake_point_spread", &run).is_nan());
        assert!(!ExperimentMeasures::higher_is_better("tech_time") && !ExperimentMeasures::higher_is_better("corner_time"));
        assert!(ExperimentMeasures::higher_is_better("exit_speed") && ExperimentMeasures::higher_is_better("apex_grip"));
        assert_eq!(
            ["tech_time", "min_speed", "apex_grip"].map(ExperimentMeasures::unit),
            ["s", "km/h", "m/s\u{b2}"]
        );
    }
}
