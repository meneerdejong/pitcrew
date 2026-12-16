//! What the data layer of the coaches needs from C# files that are ported elsewhere, in the smallest form that does
//! the work: the read side of a piece of session trace (`SessionTrace.cs`: `TraceWindow`, its grid step and its
//! flags), the read side of one corner pass (`CornerRun.cs`), the kinds of finding (`CornerDiagnosis.cs`:
//! `FindingKind`). The grip bands (`Setup/GripEnvelope.cs`: `GripBand`, `CorneringBand`) are the setup module's own,
//! re-exported here.
//!
//! The ports of those files implement the traits for their own types and can take the enums over (or re-export them)
//! as they are: the names and the order of the variants are the C#'s.

/// `SessionTrace.Step`: the session trace lies on a fixed grid of this many metres.
pub const TRACE_STEP: f32 = 2.0;

/// The flags of a trace point (`SessionTrace.Flag...`).
pub mod trace_flags {
    pub const INVALIDATED: u8 = 1;
    pub const IN_PIT: u8 = 2;
    pub const TRAFFIC: u8 = 4;
    pub const OFF_TRACK: u8 = 8;
    pub const WIDE: u8 = 16;
    pub const YELLOW: u8 = 32;
    /// A car close in front (`CoachSample.TrafficAhead`): its tow or its braking may have made the run.
    pub const TOW: u8 = 64;
}

/// A piece of trace on the fixed grid, from unrolled distance [`start_u`](Self::start_u): what `TraceWindow` gives
/// to read. All slices are [`count`](Self::count) long.
pub trait TraceView {
    fn start_u(&self) -> f32;
    fn time(&self) -> &[f32];
    /// m/s.
    fn speed(&self) -> &[f32];
    fn throttle(&self) -> &[f32];
    fn brake(&self) -> &[f32];
    fn x(&self) -> &[f32];
    fn z(&self) -> &[f32];
    /// Bits of [`trace_flags`].
    fn flags(&self) -> &[u8];

    fn count(&self) -> usize {
        self.speed().len()
    }

    fn u_at(&self, i: usize) -> f32 {
        self.start_u() + i as f32 * TRACE_STEP
    }

    /// The grid index at distance u, kept inside the window.
    fn index_at(&self, u: f32) -> usize {
        let i = ((u - self.start_u()) / TRACE_STEP).round_ties_even() as i64;
        i.clamp(0, self.count() as i64 - 1) as usize
    }

    /// The time at distance u, straight between the grid points.
    fn time_at(&self, u: f32) -> f32 {
        let f = (u - self.start_u()) / TRACE_STEP;
        let i = (f.floor() as i64).clamp(0, self.count() as i64 - 2) as usize;
        let frac = (f - i as f32).clamp(0.0, 1.0);
        let time = self.time();
        time[i] + (time[i + 1] - time[i]) * frac
    }

    fn has_positions(&self) -> bool {
        let (x, z) = (self.x(), self.z());
        (0..self.count()).step_by(10).any(|i| x[i] != 0.0 || z[i] != 0.0)
    }
}

/// One thing that went differently in a corner than on the best pass (`CornerDiagnosis.cs`).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum FindingKind {
    BrakeEarly,
    BrakeLate,
    BrakeTooSoft,
    BrakeTooHard,
    /// Off the brake before turning in: no trail braking.
    ReleaseTooEarly,
    TurnInEarly,
    TurnInLate,
    ApexSlow,
    ApexFast,
    ThrottleLate,
    /// On the throttle and off again: too early or too much.
    ThrottleEarly,
    /// On the throttle in time, but far from full.
    ThrottleTimid,
    LineEntryInside,
    LineApexWide,
    LineExitInside,
    LineExitWide,
    LiftInFlat,
    LiftTooMuch,
    Gear,
    ExitSlow,
    /// The brake point moves from lap to lap (Value: the spread in metres, Reference: what still counts as the same).
    /// Not a difference with the best pass but between passes: the first rung of the skill ladder (SkillLadder).
    BrakePointVaries,
    /// Braking starts with the wheel still turned from the corner before (Value: steering at the brake point in
    /// percent of lock, Reference: on the best pass). The track guides keep saying it (Oulton's Shell Oils, Portimão
    /// 3/8/11/13, Bathurst's Forrest's Elbow): get the car straight first, braking with lock on stops longer and
    /// unsettles the car.
    BrakeWhileTurning,
    /// Less cornering grip at the slowest point than on the best pass, and slower there (Value: percent less grip):
    /// the tyres had more to give, so the speed is in the driver's commitment, not in the line. From the car's
    /// accelerations (CornerRun.ApexLat).
    GripLeftApex,
    /// The total grip sags between the hardest braking and the slowest point (Value: percent less than on the best
    /// pass): the brake comes off before the car turns and it coasts. The measure that follows the corner time most
    /// closely (26 Oct 2026).
    GripUnusedEntry,
    /// Less grip used from the slowest point to the exit on the throttle (Value: percent less than on the best pass).
    GripUnusedExit,
    /// Slower at the slowest point with the tyres just as loaded as on the best pass: the arc is tighter (Value:
    /// metres less radius). Not the grip but the line: more track on the way in, so the corner opens up.
    LineTight,
}

/// The bands the grip of a car is measured in (`Setup/GripEnvelope.cs`): cornering slow (under 100 km/h), medium and
/// fast (over 160), and braking. The setup module's own, re-exported so the coaches' paths keep working.
pub use crate::setup::grip_envelope::GripBand;

/// The corner band at this speed (m/s): slow under 100 km/h, fast over 160 (`GripEnvelope.CorneringBand`).
pub fn cornering_band(speed: f32) -> GripBand {
    crate::setup::grip_envelope::GripEnvelope::cornering_band(speed)
}

/// One pass of one corner, as far as the knowledge layer reads it (`CornerRun.cs`). Places are distances in the lap
/// (metres from the line), speeds m/s, accelerations m/s² (NaN when the game gives none).
pub trait CornerPass {
    fn turn_number(&self) -> i32;
    /// Which lap of the session trace (for the order).
    fn lap(&self) -> i32;
    fn valid(&self) -> bool;
    /// A car within about a second, or alongside.
    fn in_traffic(&self) -> bool;
    fn brake_point(&self) -> Option<f32>;
    fn lift_point(&self) -> Option<f32>;
    fn throttle_on(&self) -> Option<f32>;
    fn min_speed(&self) -> f32;
    /// At the brake point or the start of the corner.
    fn entry_speed(&self) -> f32;
    /// 40 m after the corner.
    fn exit_speed(&self) -> f32;
    /// The time the driver has in his own hands: the corner and the first stretch of straight after it.
    fn tech_time(&self) -> f32;
    /// The hardest cornering anywhere in the corner.
    fn peak_lat(&self) -> f32;
    /// The speed at [`peak_lat`](Self::peak_lat).
    fn peak_lat_speed(&self) -> f32;
    /// The vertical acceleration (up, without gravity) at [`peak_lat`](Self::peak_lat); 0 when the game gives none.
    fn peak_lat_vert(&self) -> f32;
    /// Hardest deceleration under braking (positive), NaN without braking.
    fn peak_decel(&self) -> f32;
    /// The speed at [`peak_decel`](Self::peak_decel).
    fn peak_decel_speed(&self) -> f32;

    fn braked(&self) -> bool {
        self.brake_point().is_some()
    }
    fn min_speed_kph(&self) -> f32 {
        self.min_speed() * 3.6
    }
}

impl<T: CornerPass + ?Sized> CornerPass for &T {
    fn turn_number(&self) -> i32 {
        (**self).turn_number()
    }
    fn lap(&self) -> i32 {
        (**self).lap()
    }
    fn valid(&self) -> bool {
        (**self).valid()
    }
    fn in_traffic(&self) -> bool {
        (**self).in_traffic()
    }
    fn brake_point(&self) -> Option<f32> {
        (**self).brake_point()
    }
    fn lift_point(&self) -> Option<f32> {
        (**self).lift_point()
    }
    fn throttle_on(&self) -> Option<f32> {
        (**self).throttle_on()
    }
    fn min_speed(&self) -> f32 {
        (**self).min_speed()
    }
    fn entry_speed(&self) -> f32 {
        (**self).entry_speed()
    }
    fn exit_speed(&self) -> f32 {
        (**self).exit_speed()
    }
    fn tech_time(&self) -> f32 {
        (**self).tech_time()
    }
    fn peak_lat(&self) -> f32 {
        (**self).peak_lat()
    }
    fn peak_lat_speed(&self) -> f32 {
        (**self).peak_lat_speed()
    }
    fn peak_lat_vert(&self) -> f32 {
        (**self).peak_lat_vert()
    }
    fn peak_decel(&self) -> f32 {
        (**self).peak_decel()
    }
    fn peak_decel_speed(&self) -> f32 {
        (**self).peak_decel_speed()
    }
}

#[cfg(test)]
pub(crate) mod testing {
    //! A plain window and a plain corner pass for the tests of this folder.
    use super::*;

    #[derive(Debug, Clone, Default)]
    pub struct Window {
        pub start_u: f32,
        pub time: Vec<f32>,
        pub speed: Vec<f32>,
        pub throttle: Vec<f32>,
        pub brake: Vec<f32>,
        pub x: Vec<f32>,
        pub z: Vec<f32>,
        pub flags: Vec<u8>,
    }

    impl Window {
        pub fn new(start_u: f32, count: usize) -> Self {
            Self {
                start_u,
                time: vec![0.0; count],
                speed: vec![0.0; count],
                throttle: vec![0.0; count],
                brake: vec![0.0; count],
                x: vec![0.0; count],
                z: vec![0.0; count],
                flags: vec![0; count],
            }
        }
    }

    impl TraceView for Window {
        fn start_u(&self) -> f32 {
            self.start_u
        }
        fn time(&self) -> &[f32] {
            &self.time
        }
        fn speed(&self) -> &[f32] {
            &self.speed
        }
        fn throttle(&self) -> &[f32] {
            &self.throttle
        }
        fn brake(&self) -> &[f32] {
            &self.brake
        }
        fn x(&self) -> &[f32] {
            &self.x
        }
        fn z(&self) -> &[f32] {
            &self.z
        }
        fn flags(&self) -> &[u8] {
            &self.flags
        }
    }

    /// The fields of `CornerRun` the knowledge layer reads, with the C# defaults.
    #[derive(Debug, Clone)]
    pub struct Pass {
        pub turn_number: i32,
        pub lap: i32,
        pub valid: bool,
        pub in_traffic: bool,
        pub brake_point: Option<f32>,
        pub lift_point: Option<f32>,
        pub throttle_on: Option<f32>,
        pub min_speed: f32,
        pub entry_speed: f32,
        pub exit_speed: f32,
        pub tech_time: f32,
        pub peak_lat: f32,
        pub peak_lat_speed: f32,
        pub peak_lat_vert: f32,
        pub peak_decel: f32,
        pub peak_decel_speed: f32,
    }

    impl Default for Pass {
        fn default() -> Self {
            Self {
                turn_number: 0,
                lap: 0,
                valid: false,
                in_traffic: false,
                brake_point: None,
                lift_point: None,
                throttle_on: None,
                min_speed: 0.0,
                entry_speed: 0.0,
                exit_speed: 0.0,
                tech_time: 0.0,
                peak_lat: f32::NAN,
                peak_lat_speed: f32::NAN,
                peak_lat_vert: 0.0,
                peak_decel: f32::NAN,
                peak_decel_speed: f32::NAN,
            }
        }
    }

    impl CornerPass for Pass {
        fn turn_number(&self) -> i32 {
            self.turn_number
        }
        fn lap(&self) -> i32 {
            self.lap
        }
        fn valid(&self) -> bool {
            self.valid
        }
        fn in_traffic(&self) -> bool {
            self.in_traffic
        }
        fn brake_point(&self) -> Option<f32> {
            self.brake_point
        }
        fn lift_point(&self) -> Option<f32> {
            self.lift_point
        }
        fn throttle_on(&self) -> Option<f32> {
            self.throttle_on
        }
        fn min_speed(&self) -> f32 {
            self.min_speed
        }
        fn entry_speed(&self) -> f32 {
            self.entry_speed
        }
        fn exit_speed(&self) -> f32 {
            self.exit_speed
        }
        fn tech_time(&self) -> f32 {
            self.tech_time
        }
        fn peak_lat(&self) -> f32 {
            self.peak_lat
        }
        fn peak_lat_speed(&self) -> f32 {
            self.peak_lat_speed
        }
        fn peak_lat_vert(&self) -> f32 {
            self.peak_lat_vert
        }
        fn peak_decel(&self) -> f32 {
            self.peak_decel
        }
        fn peak_decel_speed(&self) -> f32 {
            self.peak_decel_speed
        }
    }

    #[test]
    fn the_window_reads_as_the_csharp_trace_window() {
        let mut w = Window::new(100.0, 6);
        for i in 0..6 {
            w.time[i] = i as f32;
        }
        assert_eq!(w.count(), 6);
        assert_eq!(w.u_at(3), 106.0);
        // Rounding to the even grid point at a tie, as MathF.Round does
        assert_eq!(w.index_at(101.0), 0);
        assert_eq!(w.index_at(103.0), 2);
        assert_eq!(w.index_at(50.0), 0);
        assert_eq!(w.index_at(500.0), 5);
        assert_eq!(w.time_at(105.0), 2.5);
        assert_eq!(w.time_at(1000.0), 5.0);
        assert!(!w.has_positions());
        w.x[0] = 1.0;
        assert!(w.has_positions());
        assert_eq!(cornering_band(27.0), GripBand::Slow);
        assert_eq!(cornering_band(30.0), GripBand::Medium);
        assert_eq!(cornering_band(50.0), GripBand::Fast);
    }
}
