//! Port of `Strategy/EngineerSample.cs`.

use crate::championship::dotnet::clamp_f32;
use crate::strategy::maxf;

/// Kind of session, as Carlo sees it.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum EngineerSession {
    #[default]
    Other,
    Practice,
    Qualify,
    TimeTrial,
    Formation,
    Race,
}

/// Where the car is relative to the pits.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, Default)]
pub enum PitPhase {
    #[default]
    None,
    Entering,
    InBox,
    Exiting,
    Garage,
}

/// Another car in the field, for the tactics (undercut, coming out of the pits).
///
/// `car_class` (the C# `Class`): the car's class (empty when the game does not say), for traffic and rivals in a
/// multiclass race.
#[derive(Debug, Clone, PartialEq, Default)]
pub struct EngineerCar {
    pub name: String,
    pub position: i32,
    pub laps_completed: i32,
    pub lap_distance: f32,
    pub in_pit: bool,
    pub is_player: bool,
    pub car_class: String,
}

/// One moment of measurement for Carlo. The app fills it from the telemetry, the simulation from the database; Carlo
/// himself knows nothing of games. Units: metres, seconds, litres, degrees Celsius, km/h only where it says so.
#[derive(Debug, Clone, PartialEq)]
pub struct EngineerSample {
    /// Running time in seconds (the app's clock, or the game time in the simulation).
    pub time: f32,

    pub session: EngineerSession,

    /// The race has started (green). False on the grid and in the formation lap.
    pub race_started: bool,

    /// The game is running (not in the menu). Carlo also talks in the garage, but does not measure then.
    pub in_car: bool,

    pub laps_completed: i32,
    pub lap_distance: f32,
    pub track_length: f32,
    pub last_lap_time: f32,
    pub lap_invalid: bool,
    pub session_time_remaining: f32,
    pub laps_in_event: i32,

    pub fuel_litres: f32,
    pub fuel_capacity: f32,

    /// Wear per tyre (FL, FR, RL, RR), 0 = new.
    pub tyre_wear: [f32; 4],
    pub compound: String,

    pub pit: PitPhase,
    /// A drive-through or stop-and-go is waiting to be served (the game's pit schedule).
    pub penalty_pending: bool,

    /// Rain 0..1.
    pub rain: f32,

    /// Speed in m/s.
    pub speed: f32,
    pub throttle: f32,
    pub brake: f32,
    pub steering: f32,

    /// Yaw rate (rad/s) and the sideways and forward speed in the car's frame (m/s).
    pub yaw_rate: f32,
    pub lateral_velocity: f32,
    pub longitudinal_velocity: f32,

    /// Sideways acceleration (m/s²).
    pub lateral_accel: f32,
    /// Acceleration along the car (m/s²), positive under braking (AMS2's local z). NaN: the game does not give it.
    pub longitudinal_accel: f32,

    /// Per wheel the slip angle, load (N) and camber (degrees); `None` when the game does not give them (see
    /// `TelemetryData`).
    pub tyre_slip_angle: Option<[f32; 4]>,
    pub tyre_load: Option<[f32; 4]>,
    pub tyre_camber: Option<[f32; 4]>,

    pub tyre_rps: [f32; 4],
    pub tyre_temp: [f32; 4],
    pub tyre_temp_left: [f32; 4],
    pub tyre_temp_centre: [f32; 4],
    pub tyre_temp_right: [f32; 4],
    pub brake_temp: [f32; 4],

    /// Ride height per wheel, in cm (as AMS2 and LMU give it).
    pub ride_height: [f32; 4],

    pub water_temp: f32,
    pub track_temp: f32,
    pub rpm: f32,
    pub max_rpm: f32,
    pub gear: i32,
    pub num_gears: i32,

    /// The car's settings according to the telemetry: brake bias (0..1, front), wings, TC, ABS (-1 = not there).
    pub brake_bias: f32,
    pub wing_front: f32,
    pub wing_rear: f32,
    pub tc: i32,
    pub abs: i32,

    /// Full course yellow / safety car, and whether the pits are open then.
    pub full_course_yellow: bool,
    pub pits_open: bool,

    pub position: i32,

    /// The field, or empty when the game does not give it.
    pub cars: Vec<EngineerCar>,
}

impl Default for EngineerSample {
    fn default() -> Self {
        Self {
            time: 0.0,
            session: EngineerSession::Other,
            race_started: false,
            in_car: false,
            laps_completed: 0,
            lap_distance: 0.0,
            track_length: 0.0,
            last_lap_time: 0.0,
            lap_invalid: false,
            session_time_remaining: 0.0,
            laps_in_event: 0,
            fuel_litres: 0.0,
            fuel_capacity: 0.0,
            tyre_wear: [0.0; 4],
            compound: String::new(),
            pit: PitPhase::None,
            penalty_pending: false,
            rain: 0.0,
            speed: 0.0,
            throttle: 0.0,
            brake: 0.0,
            steering: 0.0,
            yaw_rate: 0.0,
            lateral_velocity: 0.0,
            longitudinal_velocity: 0.0,
            lateral_accel: 0.0,
            longitudinal_accel: f32::NAN,
            tyre_slip_angle: None,
            tyre_load: None,
            tyre_camber: None,
            tyre_rps: [0.0; 4],
            tyre_temp: [0.0; 4],
            tyre_temp_left: [0.0; 4],
            tyre_temp_centre: [0.0; 4],
            tyre_temp_right: [0.0; 4],
            brake_temp: [0.0; 4],
            ride_height: [0.0; 4],
            water_temp: 0.0,
            track_temp: 0.0,
            rpm: 0.0,
            max_rpm: 0.0,
            gear: 0,
            num_gears: 0,
            brake_bias: 0.0,
            wing_front: 0.0,
            wing_rear: 0.0,
            tc: -1,
            abs: -1,
            full_course_yellow: false,
            pits_open: true,
            position: 0,
            cars: Vec::new(),
        }
    }
}

impl EngineerSample {
    /// Part of the running lap, 0..1.
    pub fn lap_fraction(&self) -> f32 {
        if self.track_length > 0.0 {
            clamp_f32(self.lap_distance / self.track_length, 0.0, 0.999)
        } else {
            0.0
        }
    }

    /// The lap being driven now, as the game numbers it.
    pub fn lap_in_progress(&self) -> i32 {
        self.laps_completed + 1
    }

    pub fn worst_tyre_wear(&self) -> f32 {
        maxf(maxf(self.tyre_wear[0], self.tyre_wear[1]), maxf(self.tyre_wear[2], self.tyre_wear[3]))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_fresh_sample_has_the_defaults_of_the_csharp() {
        let s = EngineerSample::default();
        assert_eq!((s.tc, s.abs), (-1, -1));
        assert!(s.longitudinal_accel.is_nan());
        assert!(s.pits_open && !s.in_car);
        assert_eq!(s.pit, PitPhase::None);
        assert_eq!(s.session, EngineerSession::Other);
        assert!(s.tyre_slip_angle.is_none() && s.cars.is_empty());
        assert_eq!(s.lap_in_progress(), 1);
    }

    #[test]
    fn the_lap_fraction_stays_under_one_and_needs_a_track_length() {
        let mut s = EngineerSample { lap_distance: 1000.0, ..Default::default() };
        assert_eq!(s.lap_fraction(), 0.0);
        s.track_length = 4000.0;
        assert_eq!(s.lap_fraction(), 0.25);
        s.lap_distance = 4100.0;
        assert_eq!(s.lap_fraction(), 0.999);
        s.lap_distance = -5.0;
        assert_eq!(s.lap_fraction(), 0.0);
    }

    #[test]
    fn the_worst_tyre_is_the_most_worn() {
        let s = EngineerSample { tyre_wear: [0.1, 0.4, 0.3, 0.2], ..Default::default() };
        assert_eq!(s.worst_tyre_wear(), 0.4);
    }
}
