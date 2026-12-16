//! CoachingEngine.BrakeTrainer.cs. The desktop drains the timed counts each tick and
//! feeds the current pressure interval to the audio device alongside other cues.
use super::coaching_engine::CoachingEngine;
use pitcrew_core::coaching::{
    BrakeBeeper, BrakeCountBeep, BrakeMeterState, BrakeTrainer, CornerCoachOptions,
};
use pitcrew_core::models::{PitMode, TelemetryData};

pub(super) struct TrainerState {
    enabled: bool,
    sound: bool,
    pub(super) countdown_wanted: bool,
    trainer: BrakeTrainer,
    beeper: BrakeBeeper,
    meter: Option<BrakeMeterState>,
    counts: Vec<BrakeCountBeep>,
}

impl Default for TrainerState {
    fn default() -> Self {
        Self {
            enabled: false,
            sound: true,
            countdown_wanted: true,
            trainer: BrakeTrainer::default(),
            beeper: BrakeBeeper::default(),
            meter: None,
            counts: Vec::new(),
        }
    }
}

impl CoachingEngine {
    pub fn set_brake_trainer_enabled(&mut self, value: bool) {
        self.brake.enabled = value;
        if !value {
            self.reset_brake_trainer();
        }
        self.apply_jack_countdown();
    }

    pub fn set_brake_trainer_sound(&mut self, value: bool) {
        self.brake.sound = value;
        if !value {
            self.brake.beeper.reset();
            self.brake.counts.clear();
        }
        self.apply_jack_countdown();
    }

    pub(super) fn apply_jack_countdown(&mut self) {
        if let Some(coach) = self.corner_coach.as_mut() {
            coach.options.countdown_enabled =
                self.brake.countdown_wanted && !(self.brake.enabled && self.brake.sound);
        }
    }

    pub fn brake_meter_now(&self) -> Option<BrakeMeterState> {
        self.brake.meter
    }

    pub fn take_brake_beeps(&mut self) -> Vec<BrakeCountBeep> {
        std::mem::take(&mut self.brake.counts)
    }

    pub fn brake_beep_interval(&self) -> Option<f32> {
        if self.brake.sound {
            BrakeBeeper::interval(self.brake.meter)
        } else {
            None
        }
    }

    pub(super) fn reset_brake_trainer(&mut self) {
        self.brake.trainer.reset();
        self.brake.beeper.reset();
        self.hide_brake_trainer();
    }

    pub(super) fn hide_brake_trainer(&mut self) {
        self.brake.meter = None;
        self.brake.counts.clear();
    }

    pub(super) fn update_brake_trainer(&mut self, t: &TelemetryData) {
        if !self.brake.enabled
            || self.corner_coach.is_none()
            || self.drift_mode
            || self.rally_mode
            || self.destruction_mode
            || t.pit_mode != PitMode::None
        {
            self.hide_brake_trainer();
            return;
        }
        let now = self.core().coach_now_f32();
        let jack_enabled = self.jack_enabled();
        let coach = self.corner_coach.as_mut().unwrap();
        self.brake.meter = self
            .brake
            .trainer
            .update(coach, t.lap_distance, t.speed, t.brake, now);
        if let Some(zone) = self.brake.trainer.take_finished() {
            if jack_enabled && !coach.options.countdown_enabled {
                coach.brake_zone_done(zone);
            }
        }
        if self.brake.sound {
            let max_shift = CornerCoachOptions::CUE_SHIFT_MOST;
            self.brake.beeper.latency =
                coach.options.audio_latency + coach.options.cue_shift.clamp(-max_shift, max_shift);
            let hold = {
                let mut core = self.core();
                core.cue_window_holds() || core.spotter_holding()
            };
            self.brake.counts =
                self.brake
                    .beeper
                    .count(self.brake.trainer.next_brake, t.speed, t.brake, hold, now);
        }
    }
}
