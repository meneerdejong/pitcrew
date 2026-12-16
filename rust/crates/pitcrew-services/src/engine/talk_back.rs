//! Port of `CoachingEngine.TalkBack.cs`: the driver talking back on the voice-note button. Carlo answers questions
//! about fuel, laps, the next stop, the gaps and the position from what he knows right now; any coach says a line
//! again; and a coach (or everyone) keeps quiet for a lap.
//!
//! An answer goes before the other lines that wait (`speak_reply`) and past the "how often" setting: the driver
//! asked. Quiet holds for one lap of distance (90 s when there are no laps, ten minutes at most): what is said then is
//! dropped, not saved for later. Carlo still calls the stop and a critical fuel level, and flags still come.

use std::rc::Rc;

use pitcrew_core::coaching::{talk_back, DriverNames, RaceFacts, TalkBack, TalkBackAsk, TalkBackFacts};
use pitcrew_core::models::tyre_wear_scale;
use pitcrew_core::models::{GameState, ParticipantData, SessionState, TelemetryData};
use pitcrew_core::strategy::race_engineer::rain_limits_for;
use pitcrew_core::strategy::{tyre_compounds, WeatherForecast};

use super::core::{fixed32, TickProgress};
use super::CoachingEngine;

fn max4(values: &[f32; 4]) -> f32 {
    values.iter().copied().fold(f32::MIN, f32::max)
}

impl CoachingEngine {
    /// From `analyze_telemetry`, every frame, in the menu and the garage too.
    pub(super) fn note_talk_back_tick(&mut self, t: &Rc<TelemetryData>) {
        self.talk_back_tick = Some(t.clone());
        let at = self.wall_now();
        self.talk_back_tick_at = at;
        self.core().tick =
            Some(TickProgress { track_length: t.track_length, laps_completed: t.laps_completed, lap_distance: t.lap_distance, at });
        self.chat_tick(t);
    }

    pub(super) fn reset_talk_back(&mut self) {
        self.core().quiet.clear();
        self.reset_chat();
    }

    /// The driver asked this coach to keep quiet, and the lap is not over yet.
    pub fn is_quiet(&self, voice: &str) -> bool {
        self.core().is_quiet(voice)
    }

    /// The coaches that keep quiet now.
    pub fn quiet_coaches(&self) -> Vec<String> {
        let mut core = self.core();
        let names: Vec<String> = core.quiet.iter().map(|(coach, _, _)| coach.clone()).collect();
        names.into_iter().filter(|coach| core.is_quiet(coach)).collect()
    }

    /// The coaches named go quiet for a lap (`quiet`) or may talk again. The first of them says so. Returns what he
    /// said, or "" when none of them is on.
    pub fn set_quiet(&mut self, coaches: &[&str], quiet: bool) -> String {
        self.pump();
        let mut core = self.core();
        let mut on: Vec<String> = Vec::new();
        for coach in coaches {
            if core.coach_on(coach) && !on.iter().any(|c| c == coach) {
                on.push(coach.to_string());
            }
        }
        if on.is_empty() {
            return String::new();
        }
        let progress = core.talk_back_progress();
        let now = core.wall.now();
        for coach in &on {
            core.quiet.retain(|(c, _, _)| c != coach);
            if quiet {
                core.quiet.push((coach.clone(), progress, now));
            }
        }
        let what =
            if quiet { format!("quiet for a lap (from {})", fixed32(progress, "F2")) } else { "may talk again".to_string() };
        core.sync_log(format!("TalkBack: {} {}", on.join(", "), what));

        let voice = on[0].clone();
        let text = core.responses.get_random_response(&voice, if quiet { "talk_quiet" } else { "talk_again" });
        if core.say_reply(&text, &voice) {
            text
        } else {
            String::new()
        }
    }

    /// Say a line again ("repeat that"), in the voice of the coach who said it.
    pub fn say_again(&mut self, coach: &str, text: &str) -> bool {
        let mut core = self.core();
        core.coach_on(coach) && core.say_reply(text, coach)
    }

    /// Carlo answers a question (fuel, laps, stop, gaps, position). Returns what he said, or "" when he is off.
    pub fn answer_question(&mut self, ask: TalkBackAsk) -> String {
        if !self.carlo_enabled() {
            return String::new();
        }
        self.ensure_engineer();
        let message = TalkBack::carlo_answer(ask, &self.talk_back_facts_now());
        let text = self.carlo_phrases.as_ref().map(|p| p.talk_text(&message)).unwrap_or_default();
        let keys: Vec<&str> = message.phrases.iter().map(|p| p.key.as_str()).collect();
        self.sync_log(format!("TalkBack: {} -> {}", ask.name(), keys.join("+")));
        if self.say_reply(&text, "Carlo") {
            text
        } else {
            String::new()
        }
    }

    /// The driver told Carlo about the race: the app has put it in his race plan already (`set_race_plan`); he says
    /// back what he took. Returns what he said, or "" when he is off.
    pub fn confirm_race_info(&mut self, facts: &RaceFacts) -> String {
        if !self.carlo_enabled() {
            return String::new();
        }
        self.ensure_engineer();
        let message = facts.confirmation();
        let text = self.carlo_phrases.as_ref().map(|p| p.talk_text(&message)).unwrap_or_default();
        let keys: Vec<&str> = message.phrases.iter().map(|p| p.key.as_str()).collect();
        let plan = self.engineer.as_ref().map(|e| e.plan().describe()).unwrap_or_default();
        self.sync_log(format!("TalkBack: race info -> {}; plan now {}", keys.join("+"), plan));
        if self.say_reply(&text, "Carlo") {
            text
        } else {
            String::new()
        }
    }

    pub(super) fn coach_on(&self, coach: &str) -> bool {
        self.core().coach_on(coach)
    }

    /// `SayReply`.
    pub(super) fn say_reply(&self, text: &str, voice: &str) -> bool {
        self.core().say_reply(text, voice)
    }

    /// In the car with telemetry (as Carlo's answers see it): out of it his own answers can only say "ask me on
    /// track".
    pub fn in_car_for_talk_back(&self) -> bool {
        self.talk_back_facts_now().in_car
    }

    /// What Carlo knows now, from the last frame and his race engineer.
    pub(super) fn talk_back_facts_now(&self) -> TalkBackFacts {
        let mut f = TalkBackFacts::default();
        let Some(t) = self.talk_back_tick.clone() else {
            return f;
        };
        if self.wall_now() - self.talk_back_tick_at > 5.0
            || !matches!(t.game_state, GameState::IngamePlaying | GameState::IngamePaused | GameState::IngameInMenuTimeTicking)
        {
            return f;
        }
        let t = t.as_ref();

        f.in_car = true;
        f.race = matches!(t.session_state, SessionState::Race | SessionState::FormationLap);
        f.fuel_litres = if t.fuel_capacity > 0.0 || t.fuel_liters() > 0.0 { t.fuel_liters() } else { -1.0 };
        f.litres_per_lap = self.engineer.as_ref().map_or(0.0, |e| e.litres_per_lap());
        f.time_left = t.session_time_remaining;
        f.lap_in_progress = t.laps_completed + 1;
        let progress = t.laps_completed as f32
            + if t.track_length > 0.0 { (t.lap_distance / t.track_length).clamp(0.0, 0.999) } else { 0.0 };

        let plan = self.engineer.as_ref().and_then(|e| e.race_plan_now());
        if f.race {
            // Carlo's own count of the race (the clock, the leader, the lap after zero) when he has a plan; else the
            // game's laps.
            let total = match plan {
                Some(plan) => plan.total_laps,
                None if t.laps_in_event > 0 && t.laps_in_event < 999 => t.laps_in_event as f32,
                None => 0.0,
            };
            if total > 0.0 {
                f.laps_to_go = (total - progress).max(0.0);
            }
            f.plan_known = plan.is_some();
            f.next_stop = plan.and_then(|p| p.next_stop()).cloned();
            if let (Some(stop), Some(engineer)) = (f.next_stop.as_ref(), self.engineer.as_ref()) {
                let work = engineer.work_for(Some(stop));
                f.next_stop_work = talk_back::StopWork {
                    fuel: work.fuel,
                    tyres: work.tyres,
                    compound: work.compound,
                    litres_per_lap: work.litres_per_lap,
                };
            }
        }

        f.position = t.position;
        let field: Vec<&ParticipantData> = t.participants.iter().filter(|p| p.is_active && !p.name.is_empty()).collect();
        // The field: the most of what the game says (the list can hold fewer cars than the race has).
        let highest = field.iter().map(|p| p.race_position).max().unwrap_or(0);
        f.cars = (field.len() as i32).max(t.num_participants).max(highest);
        if t.split_time_ahead > 0.0 {
            f.gap_ahead = t.split_time_ahead;
        }
        if t.split_time_behind > 0.0 {
            f.gap_behind = t.split_time_behind;
        }
        if t.position > 0 {
            let at = |position: i32| field.iter().find(|p| p.race_position == position);
            f.name_ahead = DriverNames::surname(at(t.position - 1).map_or("", |p| p.name.as_str()));
            f.name_behind = DriverNames::surname(at(t.position + 1).map_or("", |p| p.name.as_str()));
            f.ahead_last_lap = at(t.position - 1).map_or(0.0, |p| p.last_lap_time);
            if t.position > 1 {
                f.leader = DriverNames::surname(at(1).map_or("", |p| p.name.as_str()));
            }
        }
        self.fill_chat_facts(&mut f, t);
        f
    }

    /// The car, the weather, the laps and Carlo's advice, for the questions of the chat.
    fn fill_chat_facts(&self, f: &mut TalkBackFacts, t: &TelemetryData) {
        fn avg(a: &[f32; 4], i: usize, j: usize) -> f32 {
            if a[i] > 0.0 && a[j] > 0.0 {
                (a[i] + a[j]) / 2.0
            } else {
                f32::NAN
            }
        }
        let tyres = if t.tyre_temp_center.iter().any(|&x| x > 0.0) { &t.tyre_temp_center } else { &t.tyre_temp };
        f.tyre_front = avg(tyres, 0, 1);
        f.tyre_rear = avg(tyres, 2, 3);
        f.tyre_wear = t.tyre_wear.iter().map(|&w| tyre_wear_scale::to_worn_fraction(w)).fold(f32::MIN, f32::max);
        f.pressure_front = avg(&t.tyre_pressure, 0, 1);
        f.pressure_rear = avg(&t.tyre_pressure, 2, 3);
        self.fill_car_facts(f, t, tyres);
        if t.brake_temp.iter().any(|&x| x > 0.0) {
            f.brake_front = t.brake_temp[0].max(t.brake_temp[1]);
            f.brake_rear = t.brake_temp[2].max(t.brake_temp[3]);
            // Carlo's window for this car: by brake material, or the game's own (RaceRoom)
            f.brake_cold = self.brake_window.cold;
            f.brake_hot = self.brake_window.hot;
        }
        f.rain = t.rain_density;
        f.rain_trend = self.rain_trend_now(t.rain_density);
        let limits = rain_limits_for(Some(&self.game_name));
        f.rain_limits = talk_back::RainLimits { heavy: limits.heavy, front: limits.front, damp: limits.damp, dry: limits.dry };
        if t.track_temp > -30.0 && t.track_temp < 90.0 && t.track_temp != 0.0 {
            f.track_temp = t.track_temp;
        }
        if t.ambient_temp > -30.0 && t.ambient_temp < 60.0 && t.ambient_temp != 0.0 {
            f.air_temp = t.ambient_temp;
        }
        if let Some(plan) = self.engineer.as_ref().map(|e| e.plan()) {
            if plan.weather == WeatherForecast::RainExpected && plan.weather_change_lap > 0 {
                f.forecast_rain_lap = plan.weather_change_lap;
            }
        }
        f.damage_aero = t.aero_damage;
        f.damage_engine = t.engine_damage;
        f.damage_suspension = max4(&t.suspension_damage);
        if t.suspension_damage_overall > 0.0 {
            let known = if f.damage_suspension.is_nan() { 0.0 } else { f.damage_suspension };
            f.damage_suspension = known.max(t.suspension_damage_overall);
        }
        f.damage_brakes = max4(&t.brake_damage);
        let (last, best) = (self.chat_last_lap(), self.chat_best_lap());
        f.last_lap = if last > 0.0 {
            last
        } else if t.last_lap_time > 0.0 {
            t.last_lap_time
        } else {
            0.0
        };
        f.best_lap = if best > 0.0 {
            best
        } else if t.best_lap_time > 0.0 {
            t.best_lap_time
        } else {
            0.0
        };
        f.recent_average = self.chat_recent_average();
        if let Some(advice) = self.engineer.as_ref().and_then(|e| e.latest_advice()) {
            f.setup_advice_ready = advice.enough;
            f.setup_change = advice.changes.first().cloned();
        }
        f.compound = tyre_compounds::classify(&t.tyre_compound[0]);
        // The fastest lap of the session from the game's list; the driver's own best when it is quicker
        let mut fastest: Option<&ParticipantData> = None;
        for p in t.participants.iter().filter(|p| p.is_active && p.fastest_lap_time > 0.0 && !p.name.is_empty()) {
            if fastest.is_none_or(|f| p.fastest_lap_time < f.fastest_lap_time) {
                fastest = Some(p);
            }
        }
        if let Some(fastest) = fastest {
            f.fastest_time = fastest.fastest_lap_time;
            f.fastest_full_name = fastest.name.clone();
            f.fastest_name = DriverNames::surname(&fastest.name);
            f.fastest_is_you =
                !t.player_name.trim().is_empty() && fastest.name.trim().to_lowercase() == t.player_name.trim().to_lowercase();
        }
        if f.best_lap > 0.0 && (f.fastest_time <= 0.0 || f.best_lap < f.fastest_time - 0.0005) {
            f.fastest_time = f.best_lap;
            f.fastest_is_you = true;
        }
    }
}
