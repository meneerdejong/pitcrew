//! Port of `Coaching/CarHealth.cs`.

use super::coach_messages::CoachArg;
use super::text::fixed;
use crate::models::{tyre_flags, PitMode, PitWindowState, TelemetryData};

/// What Carlo should say: the trigger, its values ({0}...) and whether it cuts in at once.
#[derive(Debug, Clone, PartialEq)]
pub struct CarHealthCall {
    pub trigger: String,
    pub args: Vec<CoachArg>,
    pub urgent: bool,
    pub why: String,
}

impl CarHealthCall {
    fn new(trigger: impl Into<String>, args: Vec<CoachArg>, urgent: bool, why: impl Into<String>) -> Self {
        Self { trigger: trigger.into(), args, urgent, why: why.into() }
    }
}

/// The wheel as its key: the app says it in the coach's language (speech.tyre_fl ...).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub struct WheelRef {
    pub index: i32,
}

impl WheelRef {
    pub fn new(index: i32) -> Self {
        Self { index }
    }

    pub fn key(&self) -> &'static str {
        match self.index {
            0 => "speech.tyre_fl",
            1 => "speech.tyre_fr",
            2 => "speech.tyre_rl",
            _ => "speech.tyre_rr",
        }
    }
}

/// The car's health for Carlo, from data the games give that no coach used until 8 October 2026: a puncture or a lost
/// wheel (the tyre flags of AMS2 and LMU), damage per part (aero, engine, suspension and brakes per wheel, 0..1 in
/// AMS2), water and oil running hot, an overheated clutch, and the mandatory pit stop lap of an AMS2 race. Before,
/// Carlo said one general "we have damage" a session, whatever broke, and nothing at all about a flat tyre. RaceRoom
/// since 28 October: aero, engine, gearbox and the suspension as one number, and its mandatory stop window.
///
/// Per frame: [`update`](Self::update); at a new session: [`reset`](Self::reset); after a pit stop:
/// [`repaired`](Self::repaired).
#[derive(Debug, Clone)]
pub struct CarHealth {
    flags_seen: [bool; 4],
    puncture_said: [bool; 4],
    wheel_lost_said: [bool; 4],
    suspension_said: [f32; 4],
    brakes_said: [f32; 4],
    aero_said: f32,
    engine_said: f32,
    gearbox_said: f32,
    suspension_car_said: f32,
    pit_window: PitWindowState,
    last_total: f32,
    changed_at: f64,
    hot_since: f64,
    hot_said_at: f64,
    clutch_said: bool,
    mandatory_next_said_lap: i32,
    mandatory_now_said_lap: i32,
    pit_stops: i32,
    was_in_pit: bool,
    /// The game gives damage per part on a 0..1 scale (AMS2, RaceRoom; LMU only the aero). Without it, nothing about
    /// damage.
    pub damage_per_part: bool,
}

impl Default for CarHealth {
    fn default() -> Self {
        Self::new()
    }
}

impl CarHealth {
    /// Damage settles over a few frames in a crash: the report waits this long after the last change (s).
    pub const SETTLE_SECONDS: f64 = 1.5;
    /// A part counts as damaged from this much (0..1), and badly damaged from [`Self::HEAVY_DAMAGE`].
    pub const LIGHT_DAMAGE: f32 = 0.05;
    pub const HEAVY_DAMAGE: f32 = 0.3;
    /// Water above this (°C) for [`Self::HOT_SECONDS`] is overheating; oil above [`Self::OIL_HOT`].
    pub const WATER_HOT: f32 = 112.0;
    pub const OIL_HOT: f32 = 140.0;
    pub const HOT_SECONDS: f64 = 10.0;
    /// A hot engine is said again at most this often (s).
    pub const HOT_REPEAT_SECONDS: f64 = 300.0;

    pub fn new() -> Self {
        Self {
            flags_seen: [false; 4],
            puncture_said: [false; 4],
            wheel_lost_said: [false; 4],
            suspension_said: [0.0; 4],
            brakes_said: [0.0; 4],
            aero_said: 0.0,
            engine_said: 0.0,
            gearbox_said: 0.0,
            suspension_car_said: 0.0,
            pit_window: PitWindowState::None,
            last_total: 0.0,
            changed_at: -1.0,
            hot_since: -1.0,
            hot_said_at: -1e9,
            clutch_said: false,
            mandatory_next_said_lap: -1,
            mandatory_now_said_lap: -1,
            pit_stops: 0,
            was_in_pit: false,
            damage_per_part: false,
        }
    }

    pub fn reset(&mut self) {
        let damage_per_part = self.damage_per_part;
        *self = Self::new();
        self.damage_per_part = damage_per_part;
    }

    /// Out of a pit stop: repaired, new tyres. What was said starts over from what the car has now.
    pub fn repaired(&mut self, t: &TelemetryData) {
        self.puncture_said = [false; 4];
        self.wheel_lost_said = [false; 4];
        self.aero_said = t.aero_damage;
        self.engine_said = t.engine_damage;
        self.gearbox_said = t.gearbox_damage;
        self.suspension_car_said = t.suspension_damage_overall;
        for i in 0..4 {
            self.suspension_said[i] = t.suspension_damage[i];
            self.brakes_said[i] = t.brake_damage[i];
        }
        self.last_total = Self::total(t);
        self.changed_at = -1.0;
    }

    /// One frame; `now` in seconds on a clock that only runs forward.
    pub fn update(&mut self, t: &TelemetryData, now: f64, race: bool) -> Vec<CarHealthCall> {
        let mut calls = Vec::new();
        let in_pit = t.pit_mode != PitMode::None;
        if in_pit && !self.was_in_pit {
            self.pit_stops += 1;
        }
        self.was_in_pit = in_pit;

        self.tyres(t, &mut calls);
        if self.damage_per_part {
            self.damage(t, now, race, &mut calls);
        }
        if !in_pit {
            self.engine(t, now, &mut calls);
        }
        if t.clutch_overheated && !self.clutch_said && t.speed_kph() > 5.0 {
            self.clutch_said = true;
            calls.push(CarHealthCall::new("ch_clutch_hot", vec![], false, "clutch overheated"));
        }
        if race {
            self.mandatory(t, &mut calls);
        }
        calls
    }

    fn tyres(&mut self, t: &TelemetryData, calls: &mut Vec<CarHealthCall>) {
        let flags = &t.tyre_flags;
        for i in 0..4 {
            let attached = flags[i] & tyre_flags::ATTACHED != 0;
            let inflated = flags[i] & tyre_flags::INFLATED != 0;
            // A game that does not fill the flags leaves them 0: only a wheel once seen attached and inflated counts.
            if attached && inflated {
                self.flags_seen[i] = true;
                continue;
            }
            if !self.flags_seen[i] {
                continue;
            }
            if !attached && !self.wheel_lost_said[i] {
                self.wheel_lost_said[i] = true;
                calls.push(CarHealthCall::new(
                    "ch_wheel_lost",
                    vec![Self::wheel(i as i32).into()],
                    true,
                    format!("wheel {i} detached"),
                ));
            } else if attached && !inflated && !self.puncture_said[i] {
                self.puncture_said[i] = true;
                calls.push(CarHealthCall::new(
                    "ch_puncture",
                    vec![Self::wheel(i as i32).into()],
                    true,
                    format!("tyre {i} deflated"),
                ));
            }
        }
    }

    /// After a hit has settled: the part that got the most new damage, light or heavy, and for heavy damage whether
    /// to pit. A part is named again only when it got clearly worse than when it was last named.
    fn damage(&mut self, t: &TelemetryData, now: f64, race: bool, calls: &mut Vec<CarHealthCall>) {
        let total = Self::total(t);
        if total > self.last_total + 0.005 {
            self.changed_at = now;
        }
        self.last_total = total;
        if self.changed_at < 0.0 || now - self.changed_at < Self::SETTLE_SECONDS {
            return;
        }
        self.changed_at = -1.0;

        // Each candidate: (new damage since last said, current level, trigger, wheel or -1). RaceRoom gives the
        // suspension as one number for the car ("suspension_car", said without a corner) and the gearbox, which no
        // other game gives.
        let mut parts: Vec<(f32, f32, &'static str, i32)> = vec![
            (t.aero_damage - self.aero_said, t.aero_damage, "aero", -1),
            (t.engine_damage - self.engine_said, t.engine_damage, "engine", -1),
            (t.gearbox_damage - self.gearbox_said, t.gearbox_damage, "gearbox", -1),
            (
                t.suspension_damage_overall - self.suspension_car_said,
                t.suspension_damage_overall,
                "suspension_car",
                -1,
            ),
        ];
        for i in 0..4 {
            parts.push((t.suspension_damage[i] - self.suspension_said[i], t.suspension_damage[i], "suspension", i as i32));
            parts.push((t.brake_damage[i] - self.brakes_said[i], t.brake_damage[i], "brakes", i as i32));
        }
        // Suspension and engine weigh more than the same number on the bodywork: they change how the car drives or
        // lasts.
        let drives = |part: &str| matches!(part, "suspension" | "suspension_car" | "engine" | "gearbox");
        let mut worst: Option<(f32, f32, &'static str, i32)> = None;
        let mut worst_weight = f32::NEG_INFINITY;
        for p in &parts {
            if !(p.0 >= Self::LIGHT_DAMAGE && p.1 >= Self::LIGHT_DAMAGE) {
                continue;
            }
            let weight = p.0 * if drives(p.2) { 1.5 } else { 1.0 };
            // The first of the heaviest, as a stable sort leaves it in front
            if worst.is_none() || weight > worst_weight {
                worst = Some(*p);
                worst_weight = weight;
            }
        }
        let Some((gain, level, part, wheel)) = worst else {
            return;
        };

        let heavy = level >= Self::HEAVY_DAMAGE;
        let trigger = format!("ch_damage_{part}_{}", if heavy { "heavy" } else { "light" });
        let args = if wheel >= 0 { vec![Self::wheel(wheel).into()] } else { vec![] };
        let why = format!(
            "{part}{} {} (+{})",
            if wheel >= 0 { format!(" {wheel}") } else { String::new() },
            fixed(level as f64, 2),
            fixed(gain as f64, 2)
        );
        calls.push(CarHealthCall::new(trigger, args, heavy, why));
        if heavy && (drives(part) || part == "aero") {
            calls.push(CarHealthCall::new(
                if race { "ch_damage_box" } else { "ch_damage_box_practice" },
                vec![],
                false,
                "heavy damage",
            ));
        }

        // Everything is now "said" at its current level: one report per hit, not one per part.
        self.aero_said = self.aero_said.max(t.aero_damage);
        self.engine_said = self.engine_said.max(t.engine_damage);
        self.gearbox_said = self.gearbox_said.max(t.gearbox_damage);
        self.suspension_car_said = self.suspension_car_said.max(t.suspension_damage_overall);
        for i in 0..4 {
            self.suspension_said[i] = self.suspension_said[i].max(t.suspension_damage[i]);
            self.brakes_said[i] = self.brakes_said[i].max(t.brake_damage[i]);
        }
    }

    fn engine(&mut self, t: &TelemetryData, now: f64, calls: &mut Vec<CarHealthCall>) {
        let water_hot = t.water_temp >= Self::WATER_HOT && t.water_temp < 200.0; // 200+: a game that gives Kelvin or nonsense
        let oil_hot = t.oil_temp >= Self::OIL_HOT && t.oil_temp < 250.0;
        if !water_hot && !oil_hot {
            self.hot_since = -1.0;
            return;
        }
        if self.hot_since < 0.0 {
            self.hot_since = now;
        }
        if now - self.hot_since < Self::HOT_SECONDS || now - self.hot_said_at < Self::HOT_REPEAT_SECONDS {
            return;
        }
        self.hot_said_at = now;
        calls.push(if water_hot {
            CarHealthCall::new(
                "ch_water_hot",
                vec![CoachArg::Int(t.water_temp.round_ties_even() as i64)],
                false,
                format!("water {}", fixed(t.water_temp as f64, 0)),
            )
        } else {
            CarHealthCall::new(
                "ch_oil_hot",
                vec![CoachArg::Int(t.oil_temp.round_ties_even() as i64)],
                false,
                format!("oil {}", fixed(t.oil_temp as f64, 0)),
            )
        });
    }

    /// AMS2's mandatory stop (mEnforcedPitStopLap: the lap of the compulsory stop, 0 or -1 when there is none): a lap
    /// before and on the lap itself, unless the driver has already been in the pits this race. RaceRoom gives a
    /// window instead: the reader sets its last lap as that lap (in a race by laps), and its opening is said here, in
    /// a race by time too.
    fn mandatory(&mut self, t: &TelemetryData, calls: &mut Vec<CarHealthCall>) {
        let window = t.pit_window;
        if window != self.pit_window {
            // Only a change from closed: joining with the window already open is not the moment it opened
            if window == PitWindowState::Open && self.pit_window == PitWindowState::Closed {
                calls.push(CarHealthCall::new(
                    "ch_pit_window_open",
                    vec![],
                    false,
                    format!(
                        "pit window open, {}-{} {}",
                        t.pit_window_start,
                        t.pit_window_end,
                        if t.pit_window_in_minutes { "min" } else { "laps" }
                    ),
                ));
            }
            self.pit_window = window;
        }

        let lap = t.enforced_pit_stop_lap;
        // A game with a window says itself when the stop is made (a drive-through is no mandatory stop)
        if lap <= 0 || self.pit_stops > 0 && t.pit_window == PitWindowState::None {
            return;
        }
        // Making it now, or made: RaceRoom's EnforcedPitStopLap is the last lap of the window, and "mandatory stop
        // next lap, lap 8" came while the car stood in its box for that stop (Imola, 28 Oct 2026)
        if t.pit_mode != PitMode::None || matches!(t.pit_window, PitWindowState::Stopping | PitWindowState::Done) {
            return;
        }
        let current = t.laps_completed + 1;
        if current == lap - 1 && self.mandatory_next_said_lap != lap {
            self.mandatory_next_said_lap = lap;
            calls.push(CarHealthCall::new(
                "ch_mandatory_next",
                vec![CoachArg::Int(lap as i64)],
                false,
                format!("mandatory stop lap {lap}"),
            ));
        } else if current == lap && self.mandatory_now_said_lap != lap {
            self.mandatory_now_said_lap = lap;
            calls.push(CarHealthCall::new(
                "ch_mandatory_now",
                vec![CoachArg::Int(lap as i64)],
                true,
                format!("mandatory stop lap {lap}"),
            ));
        }
    }

    fn total(t: &TelemetryData) -> f32 {
        let mut sum = t.aero_damage + t.engine_damage + t.gearbox_damage + t.suspension_damage_overall;
        for i in 0..4 {
            sum += t.suspension_damage[i] + t.brake_damage[i];
        }
        sum
    }

    /// The wheel as its key: the app says it in the coach's language (speech.tyre_fl ...).
    pub fn wheel(i: i32) -> WheelRef {
        WheelRef::new(i)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const WHOLE: u32 = tyre_flags::ATTACHED | tyre_flags::INFLATED;

    fn driving() -> TelemetryData {
        TelemetryData { speed: 50.0, tyre_flags: [WHOLE; 4], water_temp: 90.0, oil_temp: 100.0, ..Default::default() }
    }

    fn triggers(calls: &[CarHealthCall]) -> Vec<&str> {
        calls.iter().map(|c| c.trigger.as_str()).collect()
    }

    #[test]
    fn a_puncture_and_a_lost_wheel_are_said_once_and_only_after_the_flags_were_seen() {
        let mut health = CarHealth::new();
        // A game that never fills the flags: nothing
        let blank = TelemetryData { speed: 50.0, ..Default::default() };
        assert!(health.update(&blank, 0.0, true).is_empty());

        let mut t = driving();
        assert!(health.update(&t, 1.0, true).is_empty());
        t.tyre_flags[1] = tyre_flags::ATTACHED;
        let calls = health.update(&t, 2.0, true);
        assert_eq!(triggers(&calls), ["ch_puncture"]);
        assert_eq!(calls[0].args, vec![CoachArg::Wheel(WheelRef::new(1))]);
        assert!(calls[0].urgent);
        assert_eq!(calls[0].why, "tyre 1 deflated");
        assert!(health.update(&t, 3.0, true).is_empty());
        t.tyre_flags[3] = 0;
        let calls = health.update(&t, 4.0, true);
        assert_eq!(triggers(&calls), ["ch_wheel_lost"]);
        assert_eq!(calls[0].why, "wheel 3 detached");
        assert_eq!(WheelRef::new(3).key(), "speech.tyre_rr");
        assert_eq!(WheelRef::new(0).key(), "speech.tyre_fl");

        // After the stop the same tyre can go again
        health.repaired(&driving());
        assert!(health.update(&driving(), 5.0, true).is_empty());
        assert_eq!(triggers(&health.update(&t, 6.0, true)), ["ch_puncture", "ch_wheel_lost"]);
    }

    #[test]
    fn damage_is_reported_once_it_has_settled_the_worst_part_first() {
        let mut health = CarHealth::new();
        health.damage_per_part = true;
        let mut t = driving();
        assert!(health.update(&t, 0.0, true).is_empty());
        // The hit: a lot on the bodywork, less on the front left suspension, which weighs one and a half times
        t.aero_damage = 0.20;
        t.suspension_damage[0] = 0.15;
        assert!(health.update(&t, 10.0, true).is_empty(), "still settling");
        assert!(health.update(&t, 11.0, true).is_empty());
        let calls = health.update(&t, 11.6, true);
        assert_eq!(triggers(&calls), ["ch_damage_suspension_light"]);
        assert_eq!(calls[0].args, vec![CoachArg::Wheel(WheelRef::new(0))]);
        assert!(!calls[0].urgent);
        assert_eq!(calls[0].why, "suspension 0 0.15 (+0.15)");
        // One report per hit: the bodywork is not named after it
        assert!(health.update(&t, 20.0, true).is_empty());

        // Heavy engine damage: said at once as urgent, with the call to box (another one in practice)
        t.engine_damage = 0.4;
        health.update(&t, 30.0, false);
        let calls = health.update(&t, 31.5, false);
        assert_eq!(triggers(&calls), ["ch_damage_engine_heavy", "ch_damage_box_practice"]);
        assert!(calls[0].urgent && !calls[1].urgent);
        assert_eq!(calls[0].why, "engine 0.40 (+0.40)");

        // Heavy brake damage alone is no reason to box
        t.brake_damage[2] = 0.5;
        health.update(&t, 40.0, true);
        assert_eq!(triggers(&health.update(&t, 42.0, true)), ["ch_damage_brakes_heavy"]);

        // Without damage per part nothing is said about damage
        let mut other = CarHealth::new();
        other.update(&driving(), 0.0, true);
        other.update(&t, 1.0, true);
        assert!(other.update(&t, 5.0, true).is_empty());
    }

    #[test]
    fn a_hot_engine_is_said_after_ten_seconds_and_again_after_five_minutes() {
        let mut health = CarHealth::new();
        let mut t = driving();
        t.water_temp = 115.4;
        assert!(health.update(&t, 0.0, false).is_empty());
        assert!(health.update(&t, 9.0, false).is_empty());
        let calls = health.update(&t, 10.0, false);
        assert_eq!(triggers(&calls), ["ch_water_hot"]);
        assert_eq!(calls[0].args, vec![CoachArg::Int(115)]);
        assert_eq!(calls[0].why, "water 115");
        assert!(health.update(&t, 200.0, false).is_empty());
        assert_eq!(triggers(&health.update(&t, 310.0, false)), ["ch_water_hot"]);

        // Kelvin is no overheating; hot oil is; nothing in the pits
        let mut oil = CarHealth::new();
        let mut k = driving();
        k.water_temp = 360.0;
        k.oil_temp = 145.5;
        oil.update(&k, 0.0, false);
        let calls = oil.update(&k, 10.0, false);
        assert_eq!(triggers(&calls), ["ch_oil_hot"]);
        assert_eq!(calls[0].args, vec![CoachArg::Int(146)]);
        let mut pits = CarHealth::new();
        let mut p = driving();
        p.water_temp = 120.0;
        p.pit_mode = PitMode::InPit;
        pits.update(&p, 0.0, false);
        assert!(pits.update(&p, 20.0, false).is_empty());
    }

    #[test]
    fn the_clutch_is_said_once_while_moving() {
        let mut health = CarHealth::new();
        let mut t = driving();
        t.clutch_overheated = true;
        t.speed = 1.0;
        assert!(health.update(&t, 0.0, false).is_empty());
        t.speed = 20.0;
        assert_eq!(triggers(&health.update(&t, 1.0, false)), ["ch_clutch_hot"]);
        assert!(health.update(&t, 2.0, false).is_empty());
        health.reset();
        assert_eq!(triggers(&health.update(&t, 3.0, false)), ["ch_clutch_hot"]);
    }

    #[test]
    fn the_mandatory_stop_is_said_a_lap_before_and_on_the_lap() {
        let mut health = CarHealth::new();
        let mut t = driving();
        t.enforced_pit_stop_lap = 8;
        t.laps_completed = 4;
        assert!(health.update(&t, 0.0, true).is_empty());
        assert!(health.update(&t, 0.0, false).is_empty(), "only in a race");
        t.laps_completed = 6;
        let calls = health.update(&t, 1.0, true);
        assert_eq!(triggers(&calls), ["ch_mandatory_next"]);
        assert_eq!(calls[0].args, vec![CoachArg::Int(8)]);
        assert!(health.update(&t, 2.0, true).is_empty());
        t.laps_completed = 7;
        let calls = health.update(&t, 3.0, true);
        assert_eq!(triggers(&calls), ["ch_mandatory_now"]);
        assert!(calls[0].urgent);

        // Already been in the pits this race (AMS2, no window): not said
        let mut stopped = CarHealth::new();
        let mut s = driving();
        s.enforced_pit_stop_lap = 8;
        s.laps_completed = 3;
        s.pit_mode = PitMode::InPit;
        stopped.update(&s, 0.0, true);
        s.pit_mode = PitMode::None;
        s.laps_completed = 6;
        assert!(stopped.update(&s, 1.0, true).is_empty());
    }

    #[test]
    fn the_pit_window_opening_is_said_when_it_was_seen_closed() {
        let mut health = CarHealth::new();
        let mut t = driving();
        t.pit_window = PitWindowState::Open;
        t.pit_window_start = 10;
        t.pit_window_end = 20;
        t.pit_window_in_minutes = true;
        assert!(health.update(&t, 0.0, true).is_empty(), "joined with the window open");

        let mut health = CarHealth::new();
        t.pit_window = PitWindowState::Closed;
        assert!(health.update(&t, 0.0, true).is_empty());
        t.pit_window = PitWindowState::Open;
        let calls = health.update(&t, 1.0, true);
        assert_eq!(triggers(&calls), ["ch_pit_window_open"]);
        assert_eq!(calls[0].why, "pit window open, 10-20 min");
        // While the stop is being made the lap of the window's end is not announced
        t.enforced_pit_stop_lap = 8;
        t.laps_completed = 6;
        t.pit_window = PitWindowState::Stopping;
        assert!(health.update(&t, 2.0, true).is_empty());
    }
}
