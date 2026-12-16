//! Port of `Drift/DriftProximity.cs`.

/// How tight the car is driving at this moment: the room to the fixed world (walls, guard rails, trees) and to the
/// nearest other car.
///
/// What a game cannot measure is NaN, not zero: zero means "almost touching". Only BeamNG fills this now; the bridge
/// there measures it itself (pitcrew.lua). AMS2 and LMU do give the positions of the other cars but nothing about the
/// edge of the track, Assetto Corsa gives neither. That is why the drift scoring first looks whether a value is there.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct DriftProximity {
    /// Room to the left of the car (m).
    pub wall_left: f32,
    /// Room to the right of the car (m).
    pub wall_right: f32,
    /// Smallest room around the car (m).
    pub wall_nearest: f32,
    /// Where that is relative to the nose (degrees, + is right).
    pub wall_bearing_deg: f32,
    /// Number of other vehicles in the world.
    pub other_count: i32,
    /// Room between the bodies of us and the nearest one (m).
    pub other_gap: f32,
    /// Where that one is relative to our nose (degrees, + is right).
    pub other_bearing_deg: f32,
    /// Difference in driving direction (degrees); around zero is the same way.
    pub other_heading_deg: f32,
    /// Closing speed (m/s, + is getting closer).
    pub other_closing: f32,
    /// Speed of that car (m/s).
    pub other_speed: f32,
    /// Its drift angle (degrees), same convention as ours.
    pub other_slip_deg: f32,
}

impl DriftProximity {
    /// Nothing measured: every game that cannot do this gives this.
    pub const NONE: DriftProximity = DriftProximity {
        wall_left: f32::NAN,
        wall_right: f32::NAN,
        wall_nearest: f32::NAN,
        wall_bearing_deg: 0.0,
        other_count: 0,
        other_gap: f32::NAN,
        other_bearing_deg: 0.0,
        other_heading_deg: 0.0,
        other_closing: 0.0,
        other_speed: 0.0,
        other_slip_deg: 0.0,
    };

    pub fn has_wall(&self) -> bool {
        !self.wall_nearest.is_nan()
    }

    pub fn has_other(&self) -> bool {
        !self.other_gap.is_nan()
    }

    /// Speed of that car in km/h, as the rest of the app reckons.
    pub fn other_speed_kmh(&self) -> f32 {
        self.other_speed * 3.6
    }
}

/// A telemetry source that also knows the room around the car (the C# `IProximitySource`). Apart from the telemetry
/// reader: it does not belong to every frame of telemetry, and most games cannot do it.
pub trait ProximitySource {
    /// The last measurement, or [`DriftProximity::NONE`].
    fn proximity(&self) -> DriftProximity;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn nothing_measured_is_nan_not_zero() {
        let none = DriftProximity::NONE;
        assert!(!none.has_wall() && !none.has_other());
        assert!(none.wall_left.is_nan() && none.wall_right.is_nan());
        assert_eq!((none.other_count, none.other_speed_kmh()), (0, 0.0));
    }

    #[test]
    fn a_measured_wall_or_car_is_seen() {
        let wall = DriftProximity { wall_nearest: 0.0, ..DriftProximity::NONE };
        assert!(wall.has_wall() && !wall.has_other());
        let other = DriftProximity { other_gap: 2.0, other_speed: 20.0, ..DriftProximity::NONE };
        assert!(other.has_other() && !other.has_wall());
        assert_eq!(other.other_speed_kmh(), 72.0);
    }
}
