//! Practice, qualifying, time trial: the setup advice, the grip against the stint before, and the fuel for the race.

use super::{GivenAdvice, RaceEngineer};
use crate::setup::grip_envelope::{GripBand, GripEnvelope};
use crate::setup::setup_advisor;
use crate::setup::setup_catalog;
use crate::setup::setup_model::{Adjust, Axle, CheckArea, SetupAdvice, SetupChange, SetupParam};
use super::fixed;
use crate::strategy::engineer_sample::{EngineerSample, PitPhase};
use crate::strategy::engineer_values::{EngineerMessage, EngineerOutput, EngineerValue};
use crate::strategy::race_plan::WeatherForecast;
use crate::strategy::strategy_calculator;

/// `$"{value:P0}"` of a float: in the current culture, as the app has it (its language: "88%" in English), "88 %"
/// in the invariant culture of a tool.
fn percent0(value: f32) -> String {
    if !value.is_finite() {
        return fixed(f64::from(value), 0);
    }
    // The exact value to two decimals, the point moved two places.
    let text = format!("{:.2}", f64::from(value));
    let negative = text.starts_with('-');
    let digits: String = text.chars().filter(char::is_ascii_digit).collect();
    let digits = digits.trim_start_matches('0');
    let digits = if digits.is_empty() { "0" } else { digits };
    crate::dotnet::current_culture::localize(&format!("{}{} %", if negative && digits != "0" { "-" } else { "" }, digits))
}

/// A float in the C# custom format `+0.0;-0.0`, in the current culture (an interpolated string: "+1,5" in Dutch).
fn signed1(value: f32) -> String {
    crate::dotnet::current_culture::localize(&crate::dotnet::number::signed_f32(value, 1))
}

impl<O: EngineerOutput> RaceEngineer<O> {
    pub(super) fn practice_tick(&mut self, s: &EngineerSample) {
        if !self.fuel.has_estimate() || s.pit != PitPhase::None {
            return;
        }
        let laps_left = self.fuel.laps_till_empty(s.fuel_litres);
        if laps_left < 0.0 {
            return;
        }

        if !self.run_dry_said && laps_left < 0.8 {
            self.run_dry_said = true;
            self.two_lap_said = true;
            self.out.say(EngineerMessage::new(3, "fuel", 10.0).add("ce_practice_run_dry", vec![]));
            return;
        }

        if self.two_lap_said || laps_left > 2.3 {
            return;
        }
        self.two_lap_said = true;

        // Does it still make this lap and the next, with some margin? Then at the end of the next.
        let next_lap = laps_left >= (1.0 - s.lap_fraction()) + 1.15;
        let mut m = EngineerMessage::new(2, "fuel", 20.0);
        m.push(
            if next_lap { "ce_practice_two_laps_next" } else { "ce_practice_two_laps_this" },
            vec![EngineerValue::LapCount(laps_left)],
        );

        // Said on the track already: the box repeats it briefly, no need to read it out a second time.
        let advice = if self.stint_advice_given { None } else { Some(self.analyse_stint(s)) };
        let news = match advice.as_ref() {
            Some(a) if a.enough => Some(self.new_advice(a)),
            _ => None,
        };
        match news {
            Some(news) if !news.is_empty() => {
                m.push("ce_setup_ready", vec![EngineerValue::ChangeCount(news.len() as i32)]);
                self.say_with_first_change(m, news);
                self.say_checks(advice.as_ref().expect("advice"));
                self.advice_given_on_track = true;
                self.stint_advice_given = true;
            }
            _ => self.out.say(m),
        }
    }

    /// In the box or the garage: now you can do something with setup advice.
    pub(super) fn practice_pit_advice(&mut self, s: &EngineerSample) {
        // What the driver told him since (talk-back in the setup screen) holds for the recap too: "gearing can't go
        // lower" at 18:48, and at 18:53 in the box "Shorten the final drive a step" all the same (LMU Monza,
        // 23 October)
        if let Some(car) = self.car.as_ref() {
            self.said_this_stint.retain(|c| !(!car.has(c.param) || car.blocked(c.param, c.axle, c.direction)));
        }
        self.say_grip_verdict(40.0, GripEnvelope::MIN_LAPS);
        if self.stint_advice_given && self.advice_given_on_track && !self.said_this_stint.is_empty() {
            // Said on the way already; now repeat it briefly, this is the moment to do it.
            let mut recap = EngineerMessage::new(1, "setup", 40.0);
            recap.push("ce_setup_recap", vec![]);
            for c in self.said_this_stint.iter().take(3) {
                recap.push("ce_change_short", vec![EngineerValue::ChangeRef(c.clone())]);
            }
            self.out.say(recap);
            self.advice_given_on_track = false;
        } else if !self.stint_advice_given {
            let advice = self.analyse_stint(s);
            if advice.enough {
                self.stint_advice_given = true;
                let news = self.new_advice(&advice);
                if advice.changes.is_empty() {
                    self.say_all_good(&advice, 40.0);
                } else if !news.is_empty() {
                    let announce = EngineerMessage::new(1, "setup", 40.0)
                        .add("ce_setup_opening", vec![EngineerValue::ChangeCount(news.len() as i32)]);
                    self.say_with_first_change(announce, news);
                    self.say_checks(&advice);
                }
            }
        }

        self.say_race_fuel_plan(s, false);
    }

    /// Advice on the track, once the stint is long enough to say something. Carlo used to speak only in the box or
    /// two laps before the tank ran dry, so a driver who leaves a practice through the menu, or who never boxes, got
    /// nothing (the second real drive: six laps and not a word). After that every eight laps, but only what is new.
    pub(super) fn practice_advice_on_track(&mut self, s: &EngineerSample) {
        if s.pit != PitPhase::None || self.stint.laps() < 3 || self.stint.seconds() < 150.0 {
            return;
        }
        self.say_grip_verdict(60.0, 6);
        if self.advice_lap > 0 && self.stint.laps() < self.advice_lap + 8 {
            return;
        }

        let advice = self.analyse_stint(s);
        if !advice.enough {
            return;
        }
        self.advice_lap = self.stint.laps();
        self.stint_advice_given = true;

        // Only what is new: a problem that was said already does not come back every stint (see new_advice).
        let news = self.new_advice(&advice);
        if advice.changes.is_empty() {
            self.say_all_good(&advice, 60.0);
        } else if !news.is_empty() {
            self.advice_given_on_track = true;
            let announce = EngineerMessage::new(1, "setup", 60.0)
                .add("ce_setup_ready", vec![EngineerValue::ChangeCount(news.len() as i32)]);
            self.say_with_first_change(announce, news);
            self.say_checks(&advice);
        }
        self.say_race_fuel_plan(s, false);
    }

    /// Once per session: what the race needs, from scratch. How much to put in the car and what to enter in the pit
    /// strategy of the game. What the tank holds now is left out on purpose: before the start it says nothing (AMS2
    /// swaps the fuel of the setup for the fuel of its pit strategy when the race begins, and a practice ends on a
    /// nearly empty tank). The second real drive got "9.5 litres on board" from the practice tank while the car stood
    /// on the grid with 63.
    pub(super) fn say_race_fuel_plan(&mut self, s: &EngineerSample, before_start: bool) {
        let lpl = self.litres_per_lap();
        if lpl <= 0.0 || self.race_fuel_said {
            return;
        }

        // In the race session itself the game knows the length (laps, or the clock); before that the plan does.
        let (total, timed) = self.race_total_laps(if before_start { Some(s) } else { None });
        if total <= 0.0 {
            if self.plan.is_set() || self.fuel_info_said || !(self.fuel.has_estimate() || before_start) {
                return;
            }
            self.fuel_info_said = true;
            self.out.say(
                EngineerMessage::new(1, "raceplan", 60.0)
                    .add("ce_practice_fuel_info", vec![EngineerValue::LitresPerLap(lpl)]),
            );
            return;
        }
        self.race_fuel_said = true;

        let r = strategy_calculator::plan(&self.input(None, total, true));
        let mut m = EngineerMessage::new(1, "raceplan", if before_start { 90.0 } else { 60.0 });
        m.push("ce_plan_for_race", vec![]);
        let minutes = if before_start && s.session_time_remaining > 0.0 {
            s.session_time_remaining / 60.0
        } else {
            self.plan.minutes as f32
        };
        Self::add_distance(&mut m, total, timed, lpl, minutes);
        if r.fuel_save_per_lap > 0.0 {
            m.push(
                "ce_plan_start_full_save",
                vec![EngineerValue::Litres(r.start_fuel), EngineerValue::LitresPerLap(r.fuel_save_per_lap)],
            );
        } else if r.stops.is_empty() {
            m.push(
                "ce_plan_start_fuel",
                vec![EngineerValue::Litres(r.start_fuel), EngineerValue::LapCount(self.plan.reserve_laps)],
            );
            m.push("ce_plan_set_no_stop", vec![]);
        } else {
            m.push("ce_plan_start_fuel_stint", vec![EngineerValue::Litres(r.start_fuel)]);
            self.add_stops(&mut m, &r, true);
        }
        if self.plan.weather == WeatherForecast::RainExpected && self.plan.weather_change_lap > 0 {
            m.push("ce_plan_forecast_rain", vec![EngineerValue::LapNumber(self.plan.weather_change_lap)]);
        }
        self.out.say(m);
        self.publish(Some(s));
    }

    /// `SetupAdvisor.Analyse` on this stint with the car set from outside, or with the one from the class table.
    fn analyse(
        &mut self,
        telemetry_has_abs: bool,
        telemetry_has_tc: bool,
        wet_now: bool,
        with_tried: bool,
    ) -> SetupAdvice {
        let tried = if with_tried { Some(self.tried.as_slice()) } else { None };
        match self.car.as_mut() {
            Some(car) => setup_advisor::analyse(&self.stint, car, &self.track, wet_now, tried),
            None => {
                let mut car = setup_catalog::for_car(
                    &self.game,
                    &self.car_name,
                    &self.car_class,
                    None,
                    telemetry_has_abs,
                    telemetry_has_tc,
                    None,
                );
                setup_advisor::analyse(&self.stint, &mut car, &self.track, wet_now, tried)
            }
        }
    }

    /// The advice of the race: what the car shows now, without what was tried (see `in_car_adjustments`).
    pub(super) fn analyse_for_race(&mut self, s: &EngineerSample) -> SetupAdvice {
        self.analyse(s.abs > 0, s.tc > 0, s.rain > 0.15, false)
    }

    fn analyse_stint(&mut self, s: &EngineerSample) -> SetupAdvice {
        let advice = self.analyse(s.abs > 0, s.tc > 0, s.rain > 0.15, true);
        self.latest_advice = Some(advice.clone());
        self.out.advice_ready(&advice);
        if self.stint.tyres().has_any() {
            let text = format!("Carlo: wielen {}", self.stint.tyres().describe());
            self.out.log(&text);
        }
        let not_adjustable = if advice.not_adjustable.is_empty() {
            String::new()
        } else {
            let names: Vec<&str> = advice.not_adjustable.iter().map(|x| x.name()).collect();
            format!(", niet verstelbaar: {}", names.join(","))
        };
        let text = format!(
            "Carlo: stint {} ronden, {} s, top {}/{} ({}), vol gas {} -> {} wijzigingen{}",
            self.stint.laps(),
            fixed(f64::from(self.stint.seconds()), 0),
            self.stint.top_gear_used(),
            self.stint.num_gears(),
            percent0(self.stint.top_gear_max_rpm_fraction()),
            percent0(self.stint.full_throttle_fraction()),
            advice.changes.len(),
            not_adjustable
        );
        self.out.log(&text);
        advice
    }

    /// "I have three changes ready for you. Listen." and the first change in one breath, the rest after it. Said as
    /// separate lines, the queue waited for a quiet stretch between them and Jack could speak in between: at
    /// Barcelona (AMS2, 22 November 2026) the first change came 12 seconds after the announcement, the last 36.
    fn say_with_first_change(&mut self, mut announce: EngineerMessage, news: Vec<EngineerMessage>) {
        let mut news = news.into_iter();
        if let Some(first) = news.next() {
            announce.phrases.extend(first.phrases);
        }
        self.out.say(announce);
        for x in news {
            self.out.say(x);
        }
    }

    /// The messages for what is new in this advice (three at most). A problem that was not named yet: the reason and
    /// the change. A problem that was named in an earlier stint and is still there: once a follow-up. With the ride
    /// height Carlo sees whether something changed (the ride height at speed); if not, the change is not in yet.
    /// Otherwise he names the next step. After that he is silent about it; the screen does show the advice.
    fn new_advice(&mut self, advice: &SetupAdvice) -> Vec<EngineerMessage> {
        let mut said: Vec<EngineerMessage> = Vec::new();
        for c in advice.changes.iter().take(3) {
            let key = (c.why, c.axle);
            let ride = self.ride_at_speed(c.axle);
            let Some(g) = self.given.get(&key).cloned() else {
                // The same change already advised for another reason (the rear tyres running hot after the exit
                // oversteer) is no news: said again as new it made five "soften the rear anti-roll bar" in one
                // practice (Laguna Seca, 21 Oct). It counts as given for this reason too, so a stint later the
                // follow-up takes it further.
                let already = self.has_advised(c.param, c.axle, c.direction);
                self.given
                    .insert(key, GivenAdvice { change: c.clone(), stint: self.stint_no, ride, followed_up: false });
                if already {
                    continue;
                }
                self.said_this_stint.push(c.clone());
                self.advice_revision += 1;
                self.last_advised = Some(c.clone());
                self.note_grip_before(c);
                said.push(EngineerMessage::new(1, format!("setup{}", said.len() + 1), 60.0).add(
                    "ce_change",
                    vec![EngineerValue::SymptomRef(c.clone()), EngineerValue::ChangeRef(c.clone())],
                ));
                continue;
            };
            if g.stint == self.stint_no || g.followed_up {
                continue;
            }
            if let Some(entry) = self.given.get_mut(&key) {
                entry.followed_up = true;
            }

            let mut m = EngineerMessage::new(1, format!("setup{}", said.len() + 1), 60.0);
            let moved = if g.change.direction == Adjust::Up { ride - g.ride } else { g.ride - ride };
            if g.change.param == SetupParam::RideHeight && ride > 0.0 && g.ride > 0.0 && moved < 0.15 {
                // The ride height at speed is the same: the change is not in yet.
                m.push(
                    "ce_change_not_in",
                    vec![EngineerValue::SymptomRef(c.clone()), EngineerValue::ChangeRef(g.change.clone())],
                );
                self.said_this_stint.push(g.change.clone());
            } else {
                self.tried.push((g.change.param, g.change.axle));
                let next = self
                    .analyse(false, false, false, true)
                    .changes
                    .into_iter()
                    .find(|x| x.why == c.why && x.axle == c.axle);
                let Some(next) = next else { continue };
                m.push("ce_still", vec![EngineerValue::SymptomRef(next.clone())]);
                m.push("ce_next_step", vec![EngineerValue::ChangeRef(next.clone())]);
                self.given
                    .insert(key, GivenAdvice { change: next.clone(), stint: self.stint_no, ride, followed_up: true });
                self.said_this_stint.push(next.clone());
                self.advice_revision += 1;
                self.last_advised = Some(next.clone());
                self.note_grip_before(&next);
            }
            said.push(m);
        }
        let text = format!(
            "Carlo: setup {} wijzigingen, {} nieuw te zeggen, al gezegd {}",
            advice.changes.len(),
            said.len(),
            self.given.len()
        );
        self.out.log(&text);
        said
    }

    fn ride_at_speed(&self, axle: Axle) -> f32 {
        if axle == Axle::Front {
            self.stint.front_ride_at_speed()
        } else {
            self.stint.rear_ride_at_speed()
        }
    }

    /// A setup step was advised: this stint's grip is what the next one is held against.
    fn note_grip_before(&mut self, change: &SetupChange) {
        let brakes = matches!(
            change.param,
            SetupParam::BrakeBias | SetupParam::BrakePressure | SetupParam::Abs | SetupParam::EngineBraking
        );
        let has_before = self.grip_before_live || self.grip_before.is_some();
        self.grip_braking = brakes || (self.grip_before_stint == self.stint_no && has_before && self.grip_braking);
        self.grip_before = None;
        self.grip_before_live = true;
        self.grip_before_stint = self.stint_no;
    }

    /// Once a later stint has enough laps: has the car more grip than in the stint the last advice came from, or
    /// less? Only what is bigger than the noise is named (the laps of both stints and what stints change by
    /// themselves), the two biggest. "The same" is not said: grip moves about 2% between stints with nothing changed,
    /// so a stint cannot show that a step did nothing (experiment-sim, 30 October 2026). Carlo cannot see whether the
    /// step went in, so the line says what it compares with: the stint before his advice. Practice only: in a race
    /// nothing changes on the car. On the track he waits for `min_laps` laps (more laps, less noise); in the box the
    /// stint is what it is.
    fn say_grip_verdict(&mut self, max_delay: f32, min_laps: usize) {
        if !(self.grip_before_live || self.grip_before.is_some()) || self.stint_no <= self.grip_before_stint {
            return;
        }
        let after = self.stint.grip();
        if !GripBand::ALL.iter().any(|b| after.laps(*b) >= min_laps) {
            return;
        }
        let before = match self.grip_before.take() {
            Some(before) => before,
            None => self.stint.grip().clone(),
        };
        self.grip_before_live = false;

        let bands: Vec<GripBand> =
            GripBand::ALL.iter().copied().filter(|b| *b != GripBand::Braking || self.grip_braking).collect();
        let (shifts, noise) = GripEnvelope::compare(&before, after, Some(&bands));
        let per_band: Vec<String> = GripBand::ALL
            .iter()
            .map(|b| {
                format!(
                    "{} {}->{} g ({}/{} ronden)",
                    b,
                    fixed(f64::from(before.value(*b) / 9.81), 2),
                    fixed(f64::from(after.value(*b) / 9.81), 2),
                    before.laps(*b),
                    after.laps(*b)
                )
            })
            .collect();
        let differences = if shifts.is_empty() {
            "geen verschil".to_owned()
        } else {
            shifts.iter().map(|x| format!("{} {}%", x.band, signed1(x.percent))).collect::<Vec<_>>().join(", ")
        };
        let text = format!(
            "Carlo: grip tegen stint {}: {}; ruis {}%, {}",
            self.grip_before_stint,
            per_band.join(", "),
            fixed(f64::from(noise), 1),
            differences
        );
        self.out.log(&text);
        if shifts.is_empty() {
            return;
        }
        let mut m = EngineerMessage::new(1, "setup-grip", max_delay);
        m.push("ce_grip_intro", vec![]);
        for x in shifts.iter().take(2) {
            m.push(
                format!(
                    "ce_grip_{}_{}",
                    if x.percent > 0.0 { "more" } else { "less" },
                    x.band.name().to_ascii_lowercase()
                ),
                vec![EngineerValue::Percent(x.percent.abs())],
            );
        }
        self.out.say(m);
    }

    /// Nothing to change: say it once, with what was checked.
    fn say_all_good(&mut self, advice: &SetupAdvice, max_delay: f32) {
        if self.all_good_said {
            return;
        }
        self.all_good_said = true;
        self.out.say(
            EngineerMessage::new(1, "setup", max_delay)
                .add(if advice.wet { "ce_setup_all_good_wet" } else { "ce_setup_all_good" }, vec![]),
        );
        self.say_checks(advice);
    }

    /// Once per session: what Carlo checked and found good (tyres, brakes, balance), with the numbers. So the driver
    /// knows that pressure, camber and springs were looked at, also when he does not have to do anything about them.
    fn say_checks(&mut self, advice: &SetupAdvice) {
        if self.checks_said || advice.checks.is_empty() {
            return;
        }
        self.checks_said = true;
        let mut m = EngineerMessage::new(1, "setup-ok", 90.0);
        for c in &advice.checks {
            // `MathF.Round`: a half goes to the even number.
            let whole = |v: f32| v.round_ties_even() as i32;
            let tens = |v: f32| ((v / 10.0).round_ties_even() * 10.0) as i32;
            match c.area {
                CheckArea::Tyres => {
                    m.push("ce_ok_tyres", vec![whole(c.a).into(), whole(c.b).into(), whole(c.c).into()]);
                }
                CheckArea::Brakes => {
                    m.push("ce_ok_brakes", vec![tens(c.a).into(), tens(c.b).into()]);
                }
                CheckArea::Balance => {
                    m.push("ce_ok_balance", vec![]);
                }
            }
        }
        self.out.say(m);
    }
}
