//! Port of `Coaching/CornerCoach.Verdicts.cs`.
//!
//! Jack and where the game takes the lap ([`TrackVerdicts`], 13 November 2026). Every game draws the line its own way;
//! the night counted, per game and track, every lap a game took and where. Jack lays those on his own corners and says
//! what stands out, in three places:
//!  - in a practice, once per track while the app runs, a lap after his overview of the lap: the corner (or the two)
//!    where this game takes the most laps;
//!  - when the game takes the driver's own lap in such a corner: that it does so there more than elsewhere, with the
//!    share of all the laps lost on this track, once per corner a session, whichever corner he is working on;
//!  - when asked ("where does the game take the lap?"): the same corners, or that none stands out, and how often all
//!    four wheels off the road cost the lap here.
//!
//! A corner is named only when several drivers lost laps there (TrackVerdicts.Spots): one driver's habit is not the
//! game's line. He says where the game takes laps, not where it lets them stand: his own rule stays two wheels on the
//! track.

use std::sync::Arc;

use super::{f, CornerCoach};
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CornerCoachOutput, TurnRef};
use crate::coaching::corner_diagnosis::by_value;
use crate::coaching::corner_run::CornerRun;
use crate::coaching::track_corner_map::TrackTurn;
use crate::coaching::track_verdicts::{LostLapSpot, TrackVerdicts};

impl<O: CornerCoachOutput> CornerCoach<O> {
    /// A second corner is named beside the first when the game took at least this share of the first's laps there.
    pub const SECOND_SPOT_SHARE: f32 = 0.6;
    /// Completed laps before the line on where the game takes laps: the overview of the lap comes first.
    pub const VERDICTS_MIN_LAPS: i32 = 2;

    pub(super) fn reset_verdicts(&mut self) {
        self.verdicts = None;
        self.verdict_spots = None;
        self.verdict_spot_said.clear();
    }

    /// What the night knows about where this game takes the lap on this track and layout, or `None` for nothing.
    pub fn set_track_verdicts(&mut self, verdicts: Option<TrackVerdicts>) {
        self.verdicts = verdicts.map(Arc::new);
        self.verdicts_id += 1;
        self.verdict_spots = None;
        if let Some(verdicts) = &self.verdicts {
            self.out.log(&format!(
                "waar het spel de ronde afkeurt: {} van {} ronden kwijt, {} rijders{}{}",
                verdicts.lost,
                verdicts.laps,
                verdicts.drivers,
                verdicts
                    .four_off_lost_share()
                    .map_or(String::new(), |four| format!(", vier wielen ernaast kost de ronde in {}%", f(four * 100.0, 0))),
                if verdicts.known() { "" } else { " (te weinig ronden)" }
            ));
        }
    }

    /// What Jack knows about where this game takes the lap here.
    pub fn verdicts(&self) -> Option<&Arc<TrackVerdicts>> {
        self.verdicts.as_ref()
    }

    /// The corners of the map where this game takes laps, most first; empty without the night's file or a final map.
    pub fn verdict_spots(&mut self) -> Vec<LostLapSpot> {
        let (Some(verdicts), Some(map)) = (self.verdicts.clone().filter(|v| v.known()), self.final_map()) else {
            return Vec::new();
        };
        if let Some(kept) = self.verdict_spots.as_ref().filter(|kept| kept.0 == self.verdicts_id && kept.1 == self.map_id) {
            return kept.2.clone();
        }
        let spots = verdicts.spots(Some(&map));
        self.verdict_spots = Some((self.verdicts_id, self.map_id, spots.clone()));
        // Every corner with what was counted there, so a corner that is not named can be seen to have been weighed
        self.out.log(&format!(
            "waar het spel de ronde afkeurt, per bocht: {}{}",
            verdicts
                .per_corner(Some(&map))
                .iter()
                .map(|s| format!("T{} {} van {} rijders ({}%)", s.turn.number, s.lost, s.drivers, f(s.share * 100.0, 0)))
                .collect::<Vec<_>>()
                .join(", "),
            if spots.is_empty() {
                "; geen bocht springt eruit".to_string()
            } else {
                format!("; eruit: {}", spots.iter().map(|s| format!("T{}", s.turn.number)).collect::<Vec<_>>().join(", "))
            }
        ));
        spots
    }

    /// The corners to name: the one where the game takes the most laps, and the next when it is nearly as many; in the
    /// order they are driven.
    fn spots_to_name(&mut self) -> Vec<LostLapSpot> {
        let spots = self.verdict_spots();
        let Some(first) = spots.first() else {
            return Vec::new();
        };
        let mut named = vec![first.clone()];
        if spots.len() > 1 && spots[1].lost as f32 >= Self::SECOND_SPOT_SHARE * first.lost as f32 {
            named.push(spots[1].clone());
        }
        named.sort_by(|a, b| by_value(&a.turn.start, &b.turn.start));
        named
    }

    /// At a lap line in a practice, a lap after the overview: where this game takes the lap on this track, once.
    pub(super) fn brief_verdicts(&mut self) {
        let Some(verdicts) = self.verdicts.clone() else {
            return;
        };
        if self.options.brief || self.completed_laps < Self::VERDICTS_MIN_LAPS || !self.time_for_new_work() {
            return;
        }
        let named = self.spots_to_name();
        if named.is_empty() {
            return;
        }
        // (whatever the capitals: the C# set compares without them)
        if !self.verdicts_briefed.insert(format!("{}|{}|{}", verdicts.game, verdicts.track, verdicts.variation).to_uppercase()) {
            return;
        }
        let map = self.map_arc();
        let mut msg = CoachMessage::with(2, "tech-overview-limits");
        if named.len() > 1 {
            msg.push("cc_ov_limits_two", vec![TurnRef::short(&named[0].turn, &map).into(), TurnRef::short(&named[1].turn, &map).into()]);
        } else {
            msg.push("cc_ov_limits", vec![TurnRef::short(&named[0].turn, &map).into()]);
        }
        self.enqueue(msg);
    }

    /// The game took the driver's lap in a corner where it takes laps from more drivers: Jack says so, with the share
    /// of all the laps lost on this track, once per corner a session. True when he did (nothing more is said about
    /// that pass).
    pub(super) fn say_verdict_spot(&mut self, run: &CornerRun, turn: &TrackTurn) -> bool {
        if self.invalid_said_lap == run.lap {
            return false;
        }
        let Some(map) = self.map.clone() else {
            return false;
        };
        let first = self.first_part(turn);
        // Where the verdict fell, not the whole stretch the corner is timed over: a lap taken far down the straight
        // after it is not this corner's
        if let Some(at) = run.limits_at {
            if TrackVerdicts::turn_of(&map, at).map(|t| t.number) != Some(first.number) {
                return false;
            }
        }
        let Some(spot) = self.verdict_spots().into_iter().find(|s| s.turn.number == first.number) else {
            return false;
        };
        if !self.verdict_spot_said.insert(first.number) {
            return false;
        }
        self.invalid_said_lap = run.lap;
        self.enqueue(CoachMessage::with(6, "tech-limits").add(
            "cc_limits_spot",
            vec![TurnRef::short(&first, &map).into(), CoachArg::Percent((spot.share * 100.0).round_ties_even())],
        ));
        // In the corner being worked on it is an attempt that did not work out, like any other pass over the limits
        if self.is_focus_part(run.turn_number) {
            self.count_spoiled_pass();
        }
        true
    }

    /// "Where does the game take the lap?": the corner or the two where it takes the most, else that no corner stands
    /// out with the share of all laps it takes; and how often all four wheels off the road cost the lap here, when the
    /// night could tell. Without the night's file (or before the map is final): that Jack cannot tell yet.
    pub fn where_laps_are_taken(&mut self) -> CoachMessage {
        let mut m = CoachMessage::with(3, "talkback");
        let (Some(verdicts), Some(map)) = (self.verdicts.clone().filter(|v| v.known()), self.final_map()) else {
            return m.add("talk_limits_unknown", vec![]);
        };
        let named = self.spots_to_name();
        if named.len() > 1 {
            m.push("talk_limits_two", vec![TurnRef::short(&named[0].turn, &map).into(), TurnRef::short(&named[1].turn, &map).into()]);
        } else if named.len() == 1 {
            m.push(
                "talk_limits_one",
                vec![TurnRef::short(&named[0].turn, &map).into(), CoachArg::Percent((named[0].share * 100.0).round_ties_even())],
            );
        } else {
            m.push(
                "talk_limits_spread",
                vec![CoachArg::Percent(if verdicts.lost > 0 { 1.0f32.max((verdicts.lost_share() * 100.0).round_ties_even()) } else { 0.0 })],
            );
        }
        if let Some(four) = verdicts.four_off_lost_share().filter(|_| !self.options.brief) {
            m.push("talk_limits_four", vec![CoachArg::Percent((four * 100.0).round_ties_even())]);
        }
        m
    }
}
