//! The field joined to Fred: the real [`ParticipantTracker`] is the commentary's
//! [`FieldTracker`](crate::commentary::FieldTracker), and the commentary hears the tracker's events
//! ([`TrackerEvents`]) at the moment they happen.
//!
//! The C# does this with `RaceCommentary.Attach(tracker)`, which subscribes to the tracker's events. Here:
//!
//! ```ignore
//! let tracker = Rc::new(ParticipantTracker::with_clock(clock));
//! commentary.attach(tracker.clone());
//! tracker.update(&frame, &mut commentary);   // every frame
//! ```

use std::rc::Rc;

use crate::commentary::{
    BattleEvent, Driver, DriverEvent, FastestLapEvent, FieldTracker, FinishEvent, IncidentEvent,
    OvertakeEvent, RaceCommentary,
};

use super::participant_tracker::{ParticipantTracker, TrackerEvents};

impl FieldTracker for ParticipantTracker {
    fn field(&self) -> Rc<[Driver]> {
        ParticipantTracker::field(self)
    }

    fn get(&self, name: &str) -> Option<Driver> {
        ParticipantTracker::get(self, name)
    }

    fn has_field(&self) -> bool {
        ParticipantTracker::has_field(self)
    }

    fn multiclass(&self) -> bool {
        ParticipantTracker::multiclass(self)
    }

    fn grid_known(&self) -> bool {
        ParticipantTracker::grid_known(self)
    }

    fn classes(&self) -> Vec<String> {
        ParticipantTracker::classes(self)
    }

    fn gap_between(&self, ahead: &str, behind: &str) -> Option<f32> {
        ParticipantTracker::gap_between(self, ahead, behind)
    }

    fn why_lost_place(&self, name: &str) -> Option<String> {
        ParticipantTracker::why_lost_place(self, name)
    }

    fn same_vehicle(&self, old_name: &str, new_name: &str) -> bool {
        ParticipantTracker::same_vehicle(self, old_name, new_name)
    }
}

/// `RaceCommentary.Attach`'s subscriptions: the commentary as the listener of the tracker it is attached to.
impl TrackerEvents for RaceCommentary {
    fn on_overtake(&mut self, e: &OvertakeEvent) {
        RaceCommentary::on_overtake(self, e)
    }

    fn on_battle(&mut self, e: &BattleEvent) {
        RaceCommentary::on_battle(self, e)
    }

    fn on_fastest_lap(&mut self, e: &FastestLapEvent) {
        RaceCommentary::on_fastest_lap(self, e)
    }

    fn on_driver_retired(&mut self, e: &DriverEvent) {
        RaceCommentary::on_driver_retired(self, e)
    }

    fn on_driver_pitting(&mut self, e: &DriverEvent) {
        RaceCommentary::on_driver_pitting(self, e)
    }

    fn on_driver_left_pits(&mut self, e: &DriverEvent) {
        RaceCommentary::on_driver_left_pits(self, e)
    }

    fn on_incident(&mut self, e: &IncidentEvent) {
        RaceCommentary::on_incident(self, e)
    }

    fn on_driver_finished(&mut self, e: &FinishEvent) {
        RaceCommentary::on_driver_finished(self, e)
    }

    fn on_leader_lap(&mut self, lap: i32) {
        RaceCommentary::on_leader_lap(self, lap)
    }
}
