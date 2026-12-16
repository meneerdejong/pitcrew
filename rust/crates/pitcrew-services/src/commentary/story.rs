//! Port of `RaceCommentary.Story.cs`.
//!
//! The thread through a race. Three beats that come back through the race, between the moments:
//!  - Fred's call: who wins it, from the pace and the gaps at the front carried to the finish, and what he expects of
//!    the player (catching the car ahead, the car behind coming, or holding the place). He comes back to it every few
//!    minutes: the call holds, or he changes it and says why.
//!  - the weather as it is: dry and how warm, a hot or a cool track, rain. Only from what the game measures.
//!  - the shape of the race: half distance, ten and five laps to go, ten and five minutes left.
//!
//! All from observed timing; the pace is the tracker's (the last two real laps), so nothing is called before lap 3.

use pitcrew_core::models::TelemetryData;

use super::clock::{self, Ticks, NEVER};
use super::race_commentary::{Deliver, RaceCommentary};
use super::speaking::Arg;
use super::stand_ins::*;

/// Fred's call: who wins it, how ("leader", "chaser", "open"), and when he made it.
#[derive(Debug, Clone)]
pub(super) struct Call {
    driver: String,
    kind: &'static str,
    at: Ticks,
}

/// What the timing says of the finish: the pick, how, the other car in the story, the pace difference and the gap.
struct Projection {
    pick: Driver,
    kind: &'static str,
    other: Driver,
    pace: f32,
    gap: f32,
}

fn who(d: &Driver) -> Arg {
    Arg::Who(d.name.clone())
}

impl RaceCommentary {
    /// How often Fred comes back to his call (seconds): every few minutes, more often in commentary mode.
    fn call_interval(&self) -> f64 {
        if self.continuous {
            240.0
        } else {
            420.0
        }
    }

    /// How often the weather is looked at (seconds); it is said when it changed, or again after `weather_again`.
    fn weather_interval(&self) -> f64 {
        if self.continuous {
            300.0
        } else {
            600.0
        }
    }

    /// The same weather said again after this long (seconds).
    fn weather_again(&self) -> f64 {
        if self.continuous {
            1200.0
        } else {
            1800.0
        }
    }

    pub(super) fn reset_story(&mut self) {
        self.call = None;
        self.player_call.clear();
        self.next_weather_talk = self.now() + clock::ticks(180.0);
        self.weather_said_at = NEVER;
        self.weather_said = None;
        self.call_holds = 0;
        self.halfway_said = false;
        self.laps_to_go_said = i32::MAX;
        self.minutes_to_go_said = f64::MAX;
    }

    /// Every frame of a race, after the narrative.
    pub(super) fn watch_story(&mut self, t: &TelemetryData, now: Ticks) {
        if !self.race_running || self.race_over || self.final_lap_said {
            return;
        }
        self.watch_phase(t);
        self.watch_call(now);
        self.watch_weather_talk(t, now);
    }

    // ── The shape of the race ─────────────────────────────────────────────

    fn watch_phase(&mut self, t: &TelemetryData) {
        if !self.has_field()
            || !self.has_race_leader()
            || self.moments.iter().any(|m| m.key == "phase")
        {
            return;
        }
        if self.laps_in_event >= 8 {
            let left = self.laps_in_event - self.leader_laps;
            // Marked as said when it was said: a gap not measured yet gives the line a moment later, not never
            if !self.halfway_said && self.leader_laps >= self.laps_in_event / 2 && left > 1 {
                self.add_phase("race_halfway", None);
                return;
            }
            for mark in [10, 5] {
                if left > mark
                    || self.laps_to_go_said <= mark
                    || left < 2
                    || (mark == 10 && self.laps_in_event < 25)
                    || (mark == 5 && self.laps_in_event < 12)
                {
                    continue;
                }
                self.add_phase("laps_to_go", Some(mark));
                break;
            }
            return;
        }
        // A timed race (an endurance race has its hours: the narrative)
        if !t.session_duration.is_finite()
            || t.session_duration < 600.0
            || t.session_duration >= 7200.0
            || t.session_time_remaining <= 0.0
        {
            return;
        }
        let remaining = t.session_time_remaining as f64;
        if !self.halfway_said && remaining <= (t.session_duration / 2.0) as f64 && remaining > 120.0
        {
            self.add_phase("race_halfway", None);
            return;
        }
        for minutes in [10, 5] {
            if remaining > (minutes * 60) as f64
                || self.minutes_to_go_said <= minutes as f64
                || remaining < 60.0
                || t.session_duration < (minutes * 60 * 2) as f32
            {
                continue;
            }
            self.add_phase("minutes_to_go", Some(minutes));
            break;
        }
    }

    fn add_phase(&mut self, trigger: &str, count: Option<i32>) {
        self.add(
            "phase",
            4,
            false,
            30.0,
            Deliver::Phase {
                trigger: trigger.to_string(),
                count,
            },
            0.0,
            None,
        );
    }

    /// What a phase moment does when its turn comes: the line, and the mark that it was said.
    pub(super) fn say_phase(&mut self, trigger: &str, count: Option<i32>) -> bool {
        let said = self.front_line(trigger, count);
        match (trigger, count) {
            ("race_halfway", _) => self.halfway_said = said,
            ("laps_to_go", Some(mark)) if said => self.laps_to_go_said = mark,
            ("minutes_to_go", Some(minutes)) if said => self.minutes_to_go_said = minutes as f64,
            _ => {}
        }
        said
    }

    /// A phase line with the front of the race: {0} the laps or minutes when given, then the leader, second, the
    /// gap.
    fn front_line(&mut self, trigger: &str, count: Option<i32>) -> bool {
        let f: Vec<Driver> = if self.multiclass() {
            self.class_field(&self.top_class())
                .into_iter()
                .filter(|d| !d.finished)
                .collect()
        } else {
            self.field()
                .iter()
                .filter(|d| !d.finished)
                .cloned()
                .collect()
        };
        if f.len() < 2 {
            return false;
        }
        let Some(gap) = self
            .tracker
            .as_ref()
            .and_then(|tr| tr.gap_between(&f[0].name, &f[1].name))
        else {
            return false;
        };
        let text = match count {
            Some(n) => self.line(
                trigger,
                &[Arg::Int(n), who(&f[0]), who(&f[1]), Arg::Secs(gap)],
            ),
            None => self.line(trigger, &[who(&f[0]), who(&f[1]), Arg::Secs(gap)]),
        };
        !text.is_empty() && self.fred(trigger, text, None)
    }

    // ── Fred's call ───────────────────────────────────────────────────────

    fn watch_call(&mut self, now: Ticks) {
        if !self.has_field()
            || !self.has_race_leader()
            || self.leader_laps < 3
            || self
                .moments
                .iter()
                .any(|m| m.key == "call" || m.key == "call-player")
        {
            return;
        }
        if let Some(call) = &self.call {
            let interval = self.call_interval() * if self.call_holds >= 2 { 2.0 } else { 1.0 };
            if clock::seconds(now - call.at) < interval {
                return;
            }
        }
        // Still too close to call: no news, nothing said
        if self.call.as_ref().is_some_and(|c| c.kind == "open")
            && self.project().is_some_and(|p| p.kind == "open")
        {
            if let Some(call) = self.call.as_mut() {
                call.at = now;
            }
            return;
        }
        self.add("call", 3, false, 30.0, Deliver::Call, 0.0, None);
    }

    /// The laps the leader still has to drive: the race's laps, or the time left at the leader's pace; `None`
    /// unknown.
    fn laps_left(&self) -> Option<i32> {
        if self.laps_in_event > 0 {
            return Some((self.laps_in_event - self.leader_laps).max(0));
        }
        let remaining = self.race_remaining?;
        let pace = self.field().first().and_then(|d| d.pace)?;
        if pace > 10.0 {
            Some((remaining / pace as f64).ceil() as i32)
        } else {
            None
        }
    }

    /// Who wins it on what the timing shows: each of the next three cars behind the leader of the top class, its
    /// gap carried to the finish at the difference in pace (ten laps when the distance is not known). Kind:
    /// "leader" (nobody gets there), "chaser" (one would be through), "open" (the first two within a second on the
    /// same pace).
    ///
    /// A call is not changed lightly: a chaser already called stays the call while it would still get within a
    /// second; the leader already called gives way only to a chaser that would be through by 1.5 s.
    fn project(&self) -> Option<Projection> {
        let all: Vec<Driver> = if self.multiclass() {
            self.class_field(&self.top_class())
        } else {
            self.field().to_vec()
        };
        let f: Vec<Driver> = all
            .into_iter()
            .filter(|d| !d.finished && !d.in_pit)
            .collect();
        if f.len() < 2 {
            return None;
        }
        let leader_pace = f[0].pace?;
        let laps = self.laps_left().unwrap_or(10);
        // the driver, the gap projected to the finish, how much quicker a lap, the gap now
        let mut chasers: Vec<(&Driver, f32, f32, f32)> = Vec::new();
        for c in f.iter().skip(1).take(3) {
            let Some(pace) = c.pace else {
                continue;
            };
            let Some(gap) = self
                .tracker
                .as_ref()
                .and_then(|tr| tr.gap_between(&f[0].name, &c.name))
            else {
                continue;
            };
            let quicker = leader_pace - pace; // a lap, positive: the chaser is quicker
            chasers.push((c, gap - quicker * laps as f32, quicker, gap));
        }
        if chasers.is_empty() {
            return None;
        }
        let current = self.call.as_ref().map(|c| c.driver.as_str()).unwrap_or("");
        if let Some(kept) = chasers.iter().find(|c| c.0.name == current) {
            if kept.1 < 1.0 && kept.2 > 0.0 {
                return Some(Projection {
                    pick: kept.0.clone(),
                    kind: "chaser",
                    other: f[0].clone(),
                    pace: kept.2,
                    gap: kept.3,
                });
            }
        }
        let mut best = &chasers[0];
        for c in &chasers[1..] {
            if c.1 < best.1 {
                best = c;
            }
        }
        let needed: f32 = if current == f[0].name { -1.5 } else { -0.5 };
        if best.1 < needed && best.2 > 0.1 {
            return Some(Projection {
                pick: best.0.clone(),
                kind: "chaser",
                other: f[0].clone(),
                pace: best.2,
                gap: best.3,
            });
        }
        let second = &f[1];
        let front_gap = self
            .tracker
            .as_ref()
            .and_then(|tr| tr.gap_between(&f[0].name, &second.name));
        if let (Some(g), Some(p2)) = (front_gap, second.pace) {
            if g < 1.0 && (leader_pace - p2).abs() < 0.15 {
                return Some(Projection {
                    pick: f[0].clone(),
                    kind: "open",
                    other: second.clone(),
                    pace: leader_pace - p2,
                    gap: g,
                });
            }
        }
        let lead = self
            .tracker
            .as_ref()
            .and_then(|tr| tr.gap_between(&f[0].name, &second.name))
            .unwrap_or(0.0);
        Some(Projection {
            pick: f[0].clone(),
            kind: "leader",
            other: second.clone(),
            pace: 0.0,
            gap: lead,
        })
    }

    pub(super) fn say_call(&mut self) -> bool {
        let Some(p) = self.project() else {
            return false;
        };
        let called = self.call.clone();
        let pick = who(&p.pick);
        let other = who(&p.other);
        // "Too close to call" was no pick: the first real call is said as a first call, not as a change of mind
        let (trigger, text) = match &called {
            None => self.first_call(&p),
            Some(call) if call.kind == "open" && p.kind != "open" => self.first_call(&p),
            // It has closed up: too close to call now
            Some(_) if p.kind == "open" => ("call_open", self.line("call_open", &[pick, other])),
            // The call stands: the leader holding on, or the chaser still coming
            Some(call) if p.pick.name == call.driver => {
                if p.kind == "chaser" {
                    (
                        "call_holds_chasing",
                        self.line(
                            "call_holds_chasing",
                            &[pick, Arg::Secs(p.gap), other, Arg::Secs(p.pace)],
                        ),
                    )
                } else {
                    (
                        "call_holds",
                        self.line("call_holds", &[pick, Arg::Secs(p.gap)]),
                    )
                }
            }
            Some(call) => (
                "call_revised",
                self.line("call_revised", &[Arg::Who(call.driver.clone()), pick]),
            ),
        };
        if text.is_empty() || !self.fred(trigger, text, None) {
            return false;
        }
        self.call_holds = if matches!(trigger, "call_holds" | "call_holds_chasing") {
            self.call_holds + 1
        } else {
            0
        };
        let fact = format!(
            "Commentator's call: {} to win ({}).",
            self.booth_name(&p.pick.name),
            p.kind
        );
        self.race_event(fact);
        self.call = Some(Call {
            driver: p.pick.name.clone(),
            kind: p.kind,
            at: self.now(),
        });
        // What he expects of the player, right after: only while the player is part of the story at the front (the
        // first five). From the midfield it made a second prediction about one driver after every call on the race.
        if (1..=5).contains(&self.player_rank) {
            self.add(
                "call-player",
                2,
                false,
                25.0,
                Deliver::PlayerCall,
                1.0,
                None,
            );
        }
        true
    }

    fn first_call(&mut self, p: &Projection) -> (&'static str, String) {
        let pick = who(&p.pick);
        let other = who(&p.other);
        match p.kind {
            "chaser" => (
                "call_chaser",
                self.line("call_chaser", &[pick, other, Arg::Secs(p.pace)]),
            ),
            "open" => ("call_open", self.line("call_open", &[pick, other])),
            _ => ("call_leader", self.line("call_leader", &[pick, other])),
        }
    }

    /// The player as one of the drivers, in the third person: catching the car ahead in the class within the laps
    /// left, the car behind catching up, or holding the place. Said when it differs from the last time.
    pub(super) fn say_player_call(&mut self) -> bool {
        let field = self.field();
        let Some(me) = field.iter().find(|d| d.is_player) else {
            return false;
        };
        let Some(my_pace) = me.pace else {
            return false;
        };
        if me.finished || me.in_pit || self.player.is_empty() {
            return false;
        }
        let laps = self.laps_left().unwrap_or(10);
        let ahead = field
            .iter()
            .find(|d| d.class == me.class && Self::rank(d) == Self::rank(me) - 1);
        let behind = field
            .iter()
            .find(|d| d.class == me.class && Self::rank(d) == Self::rank(me) + 1);
        let tracker = self.tracker.clone();
        let gap = |a: &Driver, b: &Driver| {
            tracker
                .as_ref()
                .and_then(|tr| tr.gap_between(&a.name, &b.name))
        };

        // the car ahead: how many laps until the player is with it
        let catching = ahead.and_then(|ahead| {
            let ahead_pace = ahead.pace?;
            if ahead_pace - my_pace <= 0.1 {
                return None;
            }
            let to_catch = gap(ahead, me)? / (ahead_pace - my_pace);
            (to_catch <= laps as f32).then_some((ahead, ahead_pace, to_catch))
        });
        let key: String;
        let trigger: &str;
        let text: String;
        if let Some((ahead, ahead_pace, to_catch)) = catching {
            let n = ((to_catch as f64).ceil() as i32).max(1);
            key = format!("catch:{}", ahead.name);
            trigger = "call_player_catch";
            text = self.line(
                trigger,
                &[
                    self.me(),
                    who(ahead),
                    Arg::Secs(ahead_pace - my_pace),
                    Arg::Int(n),
                ],
            );
        } else {
            let caught = behind.and_then(|behind| {
                let behind_pace = behind.pace?;
                if my_pace - behind_pace <= 0.1 {
                    return None;
                }
                let caught = gap(me, behind)? / (my_pace - behind_pace);
                (caught <= laps as f32).then_some((behind, behind_pace, caught))
            });
            if let Some((behind, behind_pace, caught)) = caught {
                let n = ((caught as f64).ceil() as i32).max(1);
                key = format!("pressure:{}", behind.name);
                trigger = "call_player_pressure";
                text = self.line(
                    trigger,
                    &[
                        self.me(),
                        who(behind),
                        Arg::Secs(my_pace - behind_pace),
                        Arg::Int(n),
                    ],
                );
            } else {
                key = format!("steady:{}", Self::rank(me));
                trigger = "call_player_steady";
                text = self.line(trigger, &[self.me(), self.pos_of(me)]);
            }
        }
        if key == self.player_call || text.is_empty() {
            return false;
        }
        if !self.fred(trigger, text, None) {
            return false;
        }
        self.player_call = key;
        true
    }

    // ── The weather ───────────────────────────────────────────────────────

    fn watch_weather_talk(&mut self, t: &TelemetryData, now: Ticks) {
        if now < self.next_weather_talk || self.moments.iter().any(|m| m.key == "weather-talk") {
            return;
        }
        let (air, track, rain) = (t.ambient_temp, t.track_temp, t.rain_density);
        let measured = (air > -30.0 && air < 60.0 && air != 0.0)
            || (track > -30.0 && track < 90.0 && track != 0.0)
            || rain > 0.05;
        if !measured {
            return;
        }
        let rain_state = if rain > 0.5 {
            2
        } else if rain > 0.05 {
            1
        } else {
            0
        };
        let changed = match self.weather_said {
            Some((said_air, said_track, said_rain)) => {
                said_rain != rain_state
                    || (said_track - track).abs() >= 3.0
                    || (said_air - air).abs() >= 3.0
            }
            None => true,
        };
        if !changed && clock::seconds(now - self.weather_said_at) < self.weather_again() {
            self.next_weather_talk = now + clock::ticks(30.0);
            return;
        }
        self.next_weather_talk = now + clock::ticks(60.0); // not said (a busier moment came first): tried again in a minute
        self.add(
            "weather-talk",
            1,
            true,
            40.0,
            Deliver::WeatherTalk {
                air,
                track,
                rain,
                rain_state,
            },
            0.0,
            None,
        );
    }

    pub(super) fn say_weather_talk(
        &mut self,
        air: f32,
        track: f32,
        rain: f32,
        rain_state: i32,
    ) -> bool {
        let whole = |v: f32| Arg::Text(self.lines.whole_number(v));
        let (trigger, args): (&str, Vec<Arg>) = if rain > 0.5 {
            ("weather_rain_heavy", vec![])
        } else if rain > 0.05 {
            ("weather_rain", vec![])
        } else if track >= 40.0 {
            ("weather_hot", vec![whole(track)])
        } else if track > 0.0 && track < 22.0 {
            ("weather_cool", vec![whole(track)])
        } else if air != 0.0 && track != 0.0 {
            ("weather_now", vec![whole(air), whole(track)])
        } else {
            return false;
        };
        let text = self.line(trigger, &args);
        if text.is_empty() || !self.fred(trigger, text, None) {
            return false;
        }
        self.weather_said = Some((air, track, rain_state));
        let now = self.now();
        self.weather_said_at = now;
        self.next_weather_talk = now + clock::ticks(self.weather_interval());
        true
    }
}
