//! Port of `Coaching/CornerCoach.Memory.cs`.
//!
//! What Jack remembers of the earlier sessions on this track ([`SessionRecall`]), said in a practice, a qualifying or
//! a time attack:
//!  - early in the session, once, the one thing worth knowing from before: the first time here (or the first time in
//!    this game on a circuit known from another game), the corner that caught you out last time, the corner we worked
//!    on last time (checked first), a run of sessions each quicker than the last, or the best to beat;
//!  - when a lap beats every earlier session with this car here (instead of the plain personal-best praise);
//!  - at the end of the session, against the best from before.
//!
//! The owner, 21 October 2026: "let the coaches have memory of previous sessions".

use super::{f, CornerCoach};
use crate::coaching::circuit_identity::CircuitIdentity;
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CoachMode, CornerCoachOutput, TurnRef};
use crate::coaching::community_insights::{CommunityCorner, CommunityInsights};
use crate::coaching::corner_diagnosis::by_value;
use crate::coaching::session_memory::SessionRecall;
use crate::coaching::track_corner_map::TrackTurn;

impl<O: CornerCoachOutput> CornerCoach<O> {
    pub fn recall(&self) -> Option<&SessionRecall> {
        self.recall.as_ref()
    }

    /// Set by the app once the earlier sessions are read (after `start_session`); `None` for none.
    pub fn set_recall(&mut self, recall: Option<SessionRecall>) {
        self.recall = recall;
        self.brief_memory(false);
    }

    pub fn community(&self) -> Option<&[CommunityCorner]> {
        self.community.as_deref()
    }

    /// What the other PitCrew drivers find hard here ([`CommunityInsights`]); set by the app when it is in.
    pub fn set_community(&mut self, community: Option<Vec<CommunityCorner>>) {
        self.community = community;
        self.brief_community();
    }

    /// Once a session in a practice, when the map is final: the corner where the other PitCrew drivers here leave the
    /// most time between their usual pass and their best. A tenth and a half or more, and the corner must be on this
    /// map.
    pub(super) fn brief_community(&mut self) {
        if self.community_said || self.mode != CoachMode::Technique || self.session_over {
            return;
        }
        let Some(list) = self.community.as_ref().filter(|list| !list.is_empty()) else {
            return;
        };
        let Some(map) = self.final_map() else {
            return;
        };
        // The corner with the most time left; the first in the list of two with as much
        let mut pick: Option<(&CommunityCorner, &TrackTurn)> = None;
        for corner in list.iter().filter(|c| !c.time_left.is_nan() && c.time_left >= 0.15) {
            let Some(turn) = CommunityInsights::on_map(corner, &map) else {
                continue;
            };
            if pick.map_or(true, |p| by_value(&corner.time_left, &p.0.time_left).is_gt()) {
                pick = Some((corner, turn));
            }
        }
        let Some((corner, turn)) = pick else {
            return;
        };
        let msg = {
            let mut msg = CoachMessage::with(3, "community");
            msg.max_delay = 240.0;
            msg.add("cc_community_corner", vec![TurnRef::new(turn, &map).into(), CoachArg::Seconds(corner.time_left)])
        };
        let log = format!(
            "community: T{} ({}), {} drivers, {} s typical, brake point moves {} m",
            turn.number,
            corner.name.as_deref().unwrap_or("-"),
            corner.drivers,
            f(corner.time_left, 2),
            f(corner.brake_spread, 1)
        );
        self.community_said = true;
        self.enqueue(msg);
        self.out.log(&log);
    }

    /// The lap just reported beat the best of every earlier session with this car here (Jack said so).
    pub fn last_lap_beat_memory(&self) -> bool {
        self.last_lap_beat_memory
    }

    pub(super) fn reset_memory(&mut self) {
        self.community = None;
        self.community_said = false;
        self.recall = None;
        self.memory_briefed = false;
        self.memory_best_said = false;
        self.last_lap_beat_memory = false;
    }

    /// Once per session, as soon as the memory and a map are there: one line, queued like his other work so it waits
    /// for a free moment (in the out-lap, usually). Without a map by the first lap line (a track without a saved
    /// map), a line that needs no corners. Nothing when there is nothing worth saying.
    pub(super) fn brief_memory(&mut self, at_lap_line: bool) {
        if self.memory_briefed || self.mode != CoachMode::Technique || self.session_over {
            return;
        }
        let Some(r) = self.recall.as_ref() else {
            return;
        };
        let map = self.final_map();
        if !r.first_visit() && map.is_none() && !at_lap_line {
            return; // the corners need the map: wait for it, at most a lap
        }
        self.memory_briefed = true;
        let mut msg = CoachMessage::with(3, "memory");
        msg.max_delay = 120.0;
        let trouble = map.as_ref().and_then(|map| r.trouble_turn(map).map(|(turn, count)| (TurnRef::short(turn, map), count)));
        let focus = map
            .as_ref()
            .and_then(|map| self.preferred_turn.and_then(|pref| map.turn_by_number(pref)).map(|turn| TurnRef::new(turn, map)));
        if let (true, Some(other_game)) = (r.first_visit(), r.most_driven_other_game()) {
            msg.push("mem_known_other_game", vec![CircuitIdentity::spoken_game(other_game).into()]);
        } else if r.first_visit() {
            msg.push("mem_first_visit", vec![]);
        }
        // Qualifying: the time to beat, no homework (Qualifying)
        else if self.qualifying {
            if r.best_same_car() > 0.0 {
                msg.push("mem_last_best", vec![CoachArg::LapTimeValue(r.best_same_car())]);
            } else {
                return;
            }
        } else if let Some((turn, count)) = trouble {
            msg.push("mem_trouble_turn", vec![turn.into(), CoachArg::Times(count)]);
        } else if let Some(focus) = focus {
            msg.push("mem_focus_again", vec![focus.into()]);
        } else if r.improving_sessions() >= 3 {
            msg.push("mem_progress", vec![r.improving_sessions().into()]);
        } else if r.best_same_car() > 0.0 {
            msg.push("mem_last_best", vec![CoachArg::LapTimeValue(r.best_same_car())]);
        } else if r.new_car() {
            msg.push("mem_new_car", vec![]);
        } else {
            return;
        }
        let log = format!(
            "memory: {} ({} earlier sessions here)",
            msg.phrases.iter().map(|p| p.key.as_str()).collect::<Vec<_>>().join(" "),
            r.sessions.len()
        );
        self.enqueue(msg);
        self.out.log(&log);
    }

    /// From `on_lap_time`: a valid lap quicker than every earlier session with this car here, said once a session (a
    /// later, still quicker lap is the plain personal best again).
    pub(super) fn check_memory_best(&mut self, lap_time: f32, valid: bool) {
        self.last_lap_beat_memory = false;
        if self.memory_best_said || !valid || self.mode != CoachMode::Technique {
            return;
        }
        let Some(best) = self.recall.as_ref().map(|r| r.best_same_car()).filter(|&best| best > 0.0) else {
            return;
        };
        let gain = best - lap_time;
        if gain < 0.05 {
            return;
        }
        self.memory_best_said = true;
        self.last_lap_beat_memory = true;
        self.enqueue(CoachMessage::with(6, "memory-best").add("mem_beat_best", vec![CoachArg::Seconds(gain)]));
    }

    /// For the wrap at the end of the session: today's best against the best of the earlier sessions.
    pub(super) fn add_memory_wrap(&self, msg: &mut CoachMessage) {
        let Some(before) = self.recall.as_ref().map(|r| r.best_same_car()).filter(|&best| best > 0.0) else {
            return;
        };
        if self.clean_laps.is_empty() {
            return;
        }
        let today = self.clean_laps.iter().copied().fold(f32::INFINITY, f32::min);
        if today < before - 0.05 {
            msg.push("mem_wrap_faster", vec![CoachArg::Seconds(before - today)]);
        } else if today - before <= 3.0 {
            msg.push("mem_wrap_slower", vec![CoachArg::Seconds(0.05f32.max(today - before))]);
        }
    }
}
