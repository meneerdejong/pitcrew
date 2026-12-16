//! The pits: one stop from the pit entry to the exit, and what Carlo says when it is done.

use super::{RaceEngineer, PIT_EXIT_SECONDS};
use crate::setup::stint_data::StintData;
use crate::strategy::engineer_sample::{EngineerSample, PitPhase};
use crate::strategy::engineer_values::{EngineerMessage, EngineerOutput, EngineerValue};
use crate::strategy::tyre_compounds::CompoundKind;

impl<O: EngineerOutput> RaceEngineer<O> {
    pub(super) fn handle_pit(&mut self, s: &EngineerSample) {
        let before = self.pit;
        let now = s.pit;
        self.pit = now;

        // One stop from the pit entry until the pit state has stayed off for PIT_EXIT_SECONDS. Assetto Corsa's pit
        // state comes partly from the pit limiter and flickers in the pit lane: in another player's Suzuka race
        // (replayed 23 Oct 2026) each flicker was a stop of its own, and Carlo said "No fuel went in" twenty times in
        // 17 s while the car waited for its fuel, then "Good stop" three times.
        if now != PitPhase::None {
            if !self.in_stop {
                self.in_stop = true;
                self.stopped_in_stop = false;
                self.pit_enter_time = s.time;
                self.pit_enter_distance = s.lap_distance;
                self.fuel_at_entry = if self.last_fuel > 0.0 { self.last_fuel } else { s.fuel_litres };
                self.wear_at_entry = s.worst_tyre_wear();
                self.penalty_at_entry = s.penalty_pending;
            }
            self.pit_off_since = f32::NAN;
            if s.speed < 2.0 || matches!(now, PitPhase::InBox | PitPhase::Garage) {
                self.stopped_in_stop = true;
            }
        } else if self.in_stop {
            if self.pit_off_since.is_nan() {
                self.pit_off_since = s.time;
            } else if s.time - self.pit_off_since >= PIT_EXIT_SECONDS {
                self.in_stop = false;
                self.pit_off_since = f32::NAN;
                // Through the pit lane without stopping (a drive-through, the limiter on out on track): no stop to
                // talk about
                if self.stopped_in_stop {
                    self.on_pit_exit(s);
                }
            }
        }

        if now == before {
            return;
        }
        let stationary = matches!(now, PitPhase::InBox | PitPhase::Garage);
        let was_stationary = matches!(before, PitPhase::InBox | PitPhase::Garage);
        if stationary && !was_stationary && self.practice_like() {
            self.practice_pit_advice(s);
        }
    }

    fn on_pit_exit(&mut self, s: &EngineerSample) {
        let refuelled = s.fuel_litres > self.fuel_at_entry + 1.0;
        let new_tyres = s.worst_tyre_wear() < self.wear_at_entry - 0.01;

        // A penalty served (RaceRoom keeps the pit state "in the box" for the whole drive-through): no stop, no new
        // stint, no mandatory stop done. Carlo said "Clean stop, no more stops" after the drive-through at Imola
        // (28 Oct 2026).
        if self.penalty_at_entry && !refuelled && !new_tyres {
            self.log_inputs(s, "penalty served");
            if self.race_like() && s.race_started {
                self.out.say(EngineerMessage::new(2, "strategy", 20.0).add("ce_penalty_served", vec![]));
            }
            return;
        }

        // Was this stop meant to bring fuel, and did the fuel go in? AMS2 only refuels what the pit menu asks for and
        // PitCrew cannot set that, so a stop can be perfectly clean and still add nothing. Saying "good stop" and
        // planning the next one a lap later (as Carlo did in the first real test race) sounds like he does not know
        // what happened.
        let no_fuel_taken = self.race_like()
            && s.race_started
            && !refuelled
            && self
                .race
                .as_ref()
                .and_then(|r| r.next_stop())
                .is_some_and(|expected| expected.fuel_to_add >= 3.0 && expected.lap <= s.lap_in_progress());

        // The time lost by the stop: the time in the pit lane minus what those metres would have cost on the track.
        if !self.pit_enter_time.is_nan()
            && self.avg_lap_time() > 0.0
            && s.track_length > 0.0
            && self.race_like()
            && s.race_started
        {
            let lane = s.time - self.pit_enter_time;
            let mut meters = s.lap_distance - self.pit_enter_distance;
            if meters < 0.0 {
                meters += s.track_length;
            }
            let racing = meters / (s.track_length / self.avg_lap_time());
            let loss = lane - racing + 2.0;
            if loss > 5.0 && loss < 120.0 {
                self.pit_loss = loss;
                self.pit_loss_measured = true;
            }
        }

        // A new stint: gathering starts again.
        self.new_stint();
        self.stint_no += 1;
        self.traffic_hold_used = false;
        self.said_this_stint.clear();
        self.stint_advice_given = false;
        self.advice_given_on_track = false;
        self.two_lap_said = false;
        self.run_dry_said = false;
        self.advice_lap = 0;
        self.lap_dirty = true;

        if !self.race_like() || !s.race_started {
            return;
        }

        // A game that gives no tyre wear at all (ACC, AC EVO: zero from start to finish) can never show new tyres:
        // there a stop in the box counts as the mandatory one, or it stayed "still to make" for the rest of the race.
        let no_wear_data = self.wear_at_entry < 0.0005 && s.worst_tyre_wear() < 0.0005 && s.laps_completed >= 2;
        if self.plan.mandatory_stops > 0 && (!self.plan.mandatory_tyre_change || new_tyres || no_wear_data) {
            self.mandatory_done += 1;
        }
        self.stops_passed = 0;
        if refuelled {
            self.critical_said = false;
        }
        self.rain_call_made = false;
        if self.dry_call_made {
            self.dry_call_let_pass(s); // still on wets after this stop: not again at once
        }
        self.dry_call_made = false;
        self.push_said = false;
        self.skip_stop_offered = false;
        self.staying_out = false;
        if self.forced_lap > 0 && self.forced_lap <= s.lap_in_progress() + 1 {
            self.forced_lap = 0;
            self.forced_compound = CompoundKind::Unknown;
        }
        self.announced_stop_lap = -1;
        self.box_now_lap = -1;

        self.spoken_stop = None;
        self.replan(s);
        self.spoken_stop = self.race.as_ref().and_then(|r| r.next_stop()).map(|n| n.lap);
        self.spoken_known = self.race.is_some();
        let mut m = EngineerMessage::new(if no_fuel_taken { 3 } else { 1 }, "strategy", 30.0);
        if no_fuel_taken {
            m.push("ce_stop_no_fuel", vec![EngineerValue::Litres(s.fuel_litres)]);
        } else {
            m.push("ce_stop_done", vec![]);
        }
        self.log_inputs(s, if no_fuel_taken { "stop without fuel" } else { "stop done" });
        if let Some(race) = self.race.as_ref() {
            match race.next_stop() {
                None => {
                    m.push(
                        if race.fuel_save_per_lap > 0.0 { "ce_stop_done_save" } else { "ce_stop_done_to_flag" },
                        vec![EngineerValue::LitresPerLap(race.fuel_save_per_lap)],
                    );
                }
                Some(next) => {
                    m.push(
                        "ce_stop_done_next",
                        vec![EngineerValue::LapNumber(next.lap), self.work(Some(next)).into()],
                    );
                }
            }
        }
        self.out.say(m);
    }

    /// `_stint = new StintData()`: the stint the last advice came from keeps its grip as it was at its end.
    pub(super) fn new_stint(&mut self) {
        if self.grip_before_live {
            self.grip_before = Some(self.stint.grip().clone());
            self.grip_before_live = false;
        }
        self.stint = StintData::new();
    }
}
