//! Port of `Coaching/CornerCoach.CarLap.cs`.
//!
//! Jack and the lap the car itself can do here ([`IdealLap`], 11 November 2026). The reference lap says what the quick
//! drivers do; this says what the car's own measured limits allow where they drive. Jack uses it in two places, and
//! only when the night calls the lap good:
//!  - in the overview of a track, once: the lap time the car's limits allow, when that is clearly under the quick
//!    laps;
//!  - when asked where the time is: the corner where the car can carry the most more than the driver's own best there.
//!
//! He does not coach a corner from it: the corner he works on still comes from the driver's own best and the quick
//! laps.

use std::sync::Arc;

use super::{f, CornerCoach};
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CornerCoachOutput};
use crate::coaching::corner_time_model::CornerTimeModel;
use crate::coaching::ideal_lap::IdealLap;
use crate::coaching::track_corner_map::TrackTurn;

impl<O: CornerCoachOutput> CornerCoach<O> {
    /// The car must be able to carry this much more through a corner than the driver's best before it is said (km/h).
    pub const CAR_MORE_KPH: f32 = 5.0;

    /// The car's lap must be this much under the quick laps before its time is worth a sentence (share of the lap).
    pub const CAR_LAP_WORTH_SHARE: f32 = 0.003;

    /// The lap the car's limits allow on this track, or `None` for none (also for one the night does not call good).
    pub fn set_car_lap(&mut self, lap: Option<IdealLap>) {
        let lap = lap.map(Arc::new);
        self.car_lap = lap.clone().filter(|lap| lap.good());
        if let Some(lap) = lap {
            self.out.log(&format!(
                "ideale ronde van de auto: {} tegen {} van de snelle ronden, {}{}",
                f(lap.lap_time, 3),
                f(lap.quick_lap_time, 3),
                lap.trust,
                if self.car_lap.is_none() { " (niet gebruikt)".to_string() } else { format!(", {} bochten", lap.corners.len()) }
            ));
        }
    }

    /// The lap the car's limits allow here, when Jack has one he trusts.
    pub fn car_lap(&self) -> Option<&Arc<IdealLap>> {
        self.car_lap.as_ref()
    }

    /// The sentence for the overview: the car's own lap, when it lies clearly under the lap Jack compares with.
    pub(super) fn car_lap_line(&self) -> Option<CoachMessage> {
        let car = self.car_lap.as_ref().filter(|_| self.rival_lap_time > 0.0)?;
        // Against the lap Jack names in the same breath: the reference lap, or the fastest lap on record
        if car.lap_time > self.rival_lap_time * (1.0 - Self::CAR_LAP_WORTH_SHARE) {
            return None;
        }
        Some(CoachMessage::with(2, "tech-overview-car").add("cc_ov_car", vec![CoachArg::LapTimeValue(car.lap_time)]))
    }

    /// The corner where the car can carry the most more than the driver's best pass there: the corner, both speeds
    /// (km/h) and about what that is worth (the corner formula's seconds per km/h at the slowest point). `None` when
    /// the car's lap is not known, the map is not final, or no corner has [`Self::CAR_MORE_KPH`] in it.
    pub fn car_has_most(&self) -> Option<(TrackTurn, f32, f32, f32)> {
        let car = self.car_lap.as_ref()?;
        let map = self.final_map()?;
        let mut most: Option<(TrackTurn, f32, f32, f32)> = None;
        for turn in &map.turns {
            let Some(own) = self.best.get(&turn.number).filter(|own| own.min_speed > 0.0) else {
                continue;
            };
            let (car_kph, own_kph) = (car.slowest_between(turn.start, turn.end) * 3.6, own.min_speed * 3.6);
            let more = car_kph - own_kph;
            if !(more >= Self::CAR_MORE_KPH) {
                continue;
            }
            let seconds = more * CornerTimeModel::seconds_per_kph(own_kph);
            if most.as_ref().map_or(true, |m| seconds > m.3) {
                most = Some((turn.clone(), car_kph, own_kph, seconds));
            }
        }
        most
    }
}
