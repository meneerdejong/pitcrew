//! Port of `RaceCommentary.cs`, "Quiet spells" and "The AI's line in a quiet spell": the track's history, the lap
//! records, the player's last race here, banter, and every other quiet spell a line of the AI.

use std::collections::BTreeSet;

use pitcrew_core::championship::dotnet::eq_ignore_case;
use pitcrew_core::coaching::session_memory::SessionMemory;

use super::clock::{self, Ticks, NEVER};
use super::narrative::NARRATIVE_ANGLES;
use super::race_commentary::{Deliver, RaceCommentary, TrackRecord};
use super::speaking::{Arg, EdReply};
use super::stand_ins::*;
use super::text;

/// Fred silent this long in a race, nothing waiting: a quiet spell.
const QUIET_FOR: f64 = 45.0;
/// On the opening lap a quiet spell is filled from this long after the start (seconds).
pub(super) const OPENING_LAP_QUIET_FROM: f64 = 20.0;
/// At most one quiet-spell line this often.
const FILLER_GAP: f64 = 100.0;
/// A rolling budget: long races keep their narration, without unlimited AI calls.
const AI_COLOUR_PER_HOUR: usize = 8;
/// The answer must come within this, or the quiet spell gets a line of the rules.
const AI_COLOUR_WAIT: f64 = 12.0;

/// The banter pairs (Fred's trigger, the second sentence is trigger + "_ed"): {0} the leader, {1} the track.
const BANTER: [&str; 8] = [
    "banter_rhythm",
    "banter_mirrors",
    "banter_coffee",
    "banter_track",
    "banter_strategy",
    "banter_lapping",
    "banter_cockpit",
    "banter_crowd",
];

/// A question to the AI that is out.
pub(super) struct AiAsk {
    persona: String,
    leader_lap: i32,
    at: Ticks,
    answer: Box<dyn AiAnswer>,
}

impl RaceCommentary {
    /// Fred silent this long, nothing waiting: a quiet spell (sooner in commentary mode).
    fn quiet_for(&self) -> f64 {
        if self.continuous {
            6.0
        } else {
            QUIET_FOR
        }
    }

    /// At most one quiet-spell line this often.
    fn filler_gap(&self) -> f64 {
        if self.continuous {
            15.0
        } else {
            FILLER_GAP
        }
    }

    /// On the opening lap a quiet spell is filled sooner (seconds), with the race as it stands.
    fn opening_lap_quiet(&self) -> f64 {
        if self.continuous {
            6.0
        } else {
            15.0
        }
    }

    /// The player's last race on this track (any car) with a noted result, for a quiet spell: "last time out here".
    /// Set by the app with the coaches' memory; `None` for none.
    pub fn set_player_history(&mut self, last_race: Option<SessionMemory>) {
        self.last_race_here = last_race;
    }

    /// The PitCrew records on this track (any car) and with the car of this session, for the quiet spells. Set by
    /// the app once the server answered; for another track than the session's it is ignored.
    pub fn set_track_records(
        &mut self,
        track: &str,
        any_car: Option<TrackRecord>,
        this_car: Option<TrackRecord>,
    ) {
        if !eq_ignore_case(track, &self.track_raw) {
            return;
        }
        self.record_track = any_car;
        self.record_car = this_car;
    }

    /// When nothing happens in the race, Fred fills the air the way a TV booth does: a piece of the track's
    /// history, who holds the lap record here and in which car, or a bit of banter. Lowest priority: any real
    /// moment goes first, and each story is told once a session.
    pub(super) fn watch_quiet(&mut self, now: Ticks, player_laps: i32) {
        if self.has_field() && !self.has_race_leader() {
            return;
        }
        // Without a field (AC, AC EVO) the leader's laps are not known: the player's own count, and the player's
        // finish ends it
        let laps = if self.has_field() {
            self.leader_laps
        } else {
            player_laps
        };
        if !self.race_running || self.race_over || self.player_finished || self.final_lap_said {
            return;
        }
        // The opening lap: no history or banter while the field sorts itself out, but no silence either; the race
        // as it stands, from twenty seconds after the start
        if laps < 1 {
            if !self.has_field()
                || self.race_start_at == NEVER
                || clock::seconds(now - self.race_start_at) < OPENING_LAP_QUIET_FROM
            {
                return;
            }
            let quiet = self.opening_lap_quiet();
            if clock::seconds(now - self.last_fred) < quiet
                || clock::seconds(now - self.last_filler) < quiet
            {
                return;
            }
            if self
                .moments
                .iter()
                .any(|m| m.priority >= 2 || m.key == "quiet")
            {
                return;
            }
            self.last_filler = now;
            self.add("quiet", 1, true, 15.0, Deliver::RaceUpdate, 0.0, None);
            return;
        }
        if clock::seconds(now - self.last_fred) < self.quiet_for()
            || clock::seconds(now - self.last_filler) < self.filler_gap()
        {
            return;
        }
        if self
            .moments
            .iter()
            .any(|m| m.priority >= 2 || m.key == "quiet")
            || self.ai_ask.is_some()
        {
            return;
        }
        self.last_filler = now;
        // Every other quiet spell a line of the AI about the race as it stands, when it's on and there is a field
        // to talk about
        while self
            .ai_requests
            .front()
            .is_some_and(|at| clock::hours(now - *at) >= 1.0)
        {
            self.ai_requests.pop_front();
        }
        if self.ai_colour.is_some()
            && self.has_field()
            && self.ai_requests.len() < AI_COLOUR_PER_HOUR
        {
            let turn = self.quiet_spells;
            self.quiet_spells += 1;
            if turn % 2 == 1 && self.ask_ai_colour(now) {
                return;
            }
        }
        self.add_rule_filler();
    }

    /// A quiet-spell line of the rules: the track's history, the records, the player's last race here, banter.
    fn add_rule_filler(&mut self) {
        self.add("quiet", 1, true, 15.0, Deliver::RuleFiller, 0.0, None);
    }

    pub(super) fn say_rule_filler(&mut self) -> bool {
        for i in 0..4 {
            let kind = (self.filler_turn + i) % 4;
            let said = match kind {
                0 => self.say_history(),
                1 => self.say_record(),
                2 => self.say_player_history(),
                _ => self.say_banter(),
            };
            if !said {
                continue;
            }
            self.filler_turn = kind + 1;
            return true;
        }
        // Commentary mode: the booth's stories are told, the race as it stands fills the quiet
        self.continuous && self.say_race_update()
    }

    fn say_history(&mut self) -> bool {
        for i in 0..self.history_facts.len() {
            if !self.filler_said.insert(format!("history:{i}")) {
                continue;
            }
            let fact = self.history_facts[i].clone();
            let text = self.line("history_fact", &[Arg::Text(fact)]);
            let ed = self.ed(0.7, "history_fact_ed", vec![]);
            return self.fred("history_fact", text, ed);
        }
        false
    }

    fn say_record(&mut self) -> bool {
        let Some(rec) = self.record_track.clone() else {
            return false;
        };
        if rec.lap_time <= 0.0 || !self.filler_said.insert("record".to_string()) {
            return false;
        }
        let holder = if rec.own && !self.player.is_empty() {
            self.me()
        } else {
            Arg::Text(rec.driver.clone())
        };
        let trigger = if rec.own {
            "record_track_field"
        } else {
            "record_track"
        };
        let text = self.line(
            trigger,
            &[
                holder,
                Arg::Lap(rec.lap_time),
                Arg::Text(self.spoken_car(&rec.car)),
            ],
        );
        let mut ed: Option<EdReply> = None;
        match self.record_car.clone() {
            Some(car) if car.lap_time > 0.0 && !eq_ignore_case(&car.car, &rec.car) => {
                let car_said = if !self.car.is_empty() {
                    self.car_spoken.clone()
                } else {
                    self.spoken_car(&car.car)
                };
                let who = if car.own && !self.player.is_empty() {
                    self.me()
                } else {
                    Arg::Text(car.driver.clone())
                };
                ed = self.ed(
                    1.0,
                    "record_car_ed",
                    vec![Arg::Text(car_said), Arg::Lap(car.lap_time), who],
                );
            }
            _ => {
                if eq_ignore_case(&rec.car, &self.car) {
                    ed = self.ed(0.8, "record_same_ed", vec![]);
                }
            }
        }
        self.fred(trigger, text, ed)
    }

    /// How the player did here last time, as a booth would bring it up: "Last time out here, X finished P4". Once a
    /// session, only with a name for the player and a noted result (in the class, when that race had classes).
    fn say_player_history(&mut self) -> bool {
        let Some(last) = self.last_race_here.clone() else {
            return false;
        };
        let Some(rank) = last.finish_rank else {
            return false;
        };
        if rank <= 0
            || self.player.is_empty()
            || !self.filler_said.insert("player-history".to_string())
        {
            return false;
        }
        // A place in a class is said with the class: "P2" alone would sound like the whole field
        let trigger = if rank == 1 {
            "mem_last_race_win"
        } else if last.class_name.is_some() {
            "mem_last_race_class"
        } else {
            "mem_last_race"
        };
        let text = if trigger == "mem_last_race_class" {
            let class = last
                .class_name
                .as_deref()
                .unwrap_or_default()
                .replace('_', " ");
            self.line(trigger, &[self.me(), Arg::Int(rank), Arg::Text(class)])
        } else {
            self.line(trigger, &[self.me(), Arg::Int(rank)])
        };
        if text.is_empty() {
            return false;
        }
        let ed_trigger = if rank == 1 {
            "mem_last_race_win_ed"
        } else if rank <= 3 {
            "mem_last_race_podium_ed"
        } else {
            "mem_last_race_ed"
        };
        let ed = self.ed(0.8, ed_trigger, vec![self.me()]);
        self.fred(trigger, text, ed)
    }

    fn say_banter(&mut self) -> bool {
        let leader = self
            .field()
            .first()
            .map(|d| d.name.clone())
            .unwrap_or_default();
        // `Banter.OrderBy(_ => _random.Next())`: a key for each, then a stable sort
        let mut order: Vec<(i32, &str)> = BANTER
            .iter()
            .map(|trigger| (self.random.next(), *trigger))
            .collect();
        order.sort_by_key(|(key, _)| *key);
        for (_, trigger) in order {
            if self.filler_said.contains(trigger) {
                continue;
            }
            // The pairs about the leader need one, and "nobody within striking distance" the gaps of a field
            if leader.is_empty() && matches!(trigger, "banter_rhythm" | "banter_lapping") {
                continue;
            }
            if !self.has_field() && trigger == "banter_mirrors" {
                continue;
            }
            let args = [
                Arg::Who(leader.clone()),
                Arg::Text(self.track_short.clone()),
            ];
            let text = self.line(trigger, &args);
            if text.is_empty() {
                continue;
            }
            self.filler_said.insert(trigger.to_string());
            let ed = self.ed(1.0, &format!("{trigger}_ed"), args.to_vec());
            return self.fred(trigger, text, ed);
        }
        false
    }

    // ═══════════════════════════════════════════════════════════════
    // The AI's line in a quiet spell (Ai/CalmMoments, layer 2)
    // ═══════════════════════════════════════════════════════════════

    fn log_ai(&mut self, line: &str) {
        if let Some(log) = self.ai_log.as_mut() {
            log(line);
        }
    }

    /// Asked when the quiet spell is due: a quiet spell can wait the second or two the AI takes, a stale line can't.
    fn ask_ai_colour(&mut self, now: Ticks) -> bool {
        let Some(facts) = self.race_facts_now() else {
            return false;
        };
        const PERSONA: &str = "Fred";
        self.ai_requests.push_back(now);
        let cancel = self.ai_session.clone();
        let answer: Box<dyn AiAnswer> = match self
            .ai_colour
            .as_mut()
            .map(|ai| ai.ask(PERSONA, &facts, &cancel))
        {
            Some(Ok(answer)) => answer,
            Some(Err(why)) => Box::new(AiPoll::Failed(why)),
            None => Box::new(AiPoll::Done(None)),
        };
        self.ai_ask = Some(AiAsk {
            persona: PERSONA.to_string(),
            leader_lap: facts.leader_lap,
            at: now,
            answer,
        });
        self.log_ai(&format!(
            "{PERSONA}, leader lap {}: asked",
            facts.leader_lap
        ));
        // A finished answer (a fake in the sims) is used at once, as it would be live a moment later
        self.watch_ai_colour(now);
        true
    }

    /// Every frame in a race: the AI's answer, once there, becomes the quiet spell's line.
    pub(super) fn watch_ai_colour(&mut self, now: Ticks) {
        let Some(mut ask) = self.ai_ask.take() else {
            return;
        };
        let after = clock::seconds(now - ask.at);
        let head = format!("{}, leader lap {}", ask.persona, ask.leader_lap);
        if after >= AI_COLOUR_WAIT {
            self.log_ai(&format!(
                "{head}: answer expired after {} s, a line of the rules instead",
                text::fixed(after, 1)
            ));
            self.add_rule_filler();
            return;
        }
        let answer = match ask.answer.poll() {
            AiPoll::Pending => {
                self.ai_ask = Some(ask);
                return;
            }
            AiPoll::Failed(why) => {
                self.log_ai(&format!("{head}: the AI failed: {why}"));
                None
            }
            AiPoll::Done(answer) => answer.map(|s| s.trim().to_string()),
        };
        let line = match answer {
            Some(line) if !line.is_empty() => line,
            _ => {
                self.log_ai(&format!(
                    "{head}: nothing to say after {} s, a line of the rules instead",
                    text::fixed(after, 1)
                ));
                self.add_rule_filler();
                return;
            }
        };
        // Something happened while the AI thought: the line is about the race as it was
        if !self.race_running
            || self.race_over
            || self.final_lap_said
            || clock::seconds(now - self.last_fred) < self.quiet_for()
            || self.moments.iter().any(|m| m.priority >= 2)
        {
            self.log_ai(&format!(
                "{head}: dropped after {} s, the race moved on",
                text::fixed(after, 1)
            ));
            return;
        }
        self.log_ai(&format!(
            "{head}: answered after {} s",
            text::fixed(after, 1)
        ));
        self.add(
            "quiet",
            1,
            true,
            15.0,
            Deliver::AiLine {
                persona: ask.persona,
                text: line,
                asked_at: ask.at,
            },
            0.0,
            None,
        );
    }

    pub(super) fn say_ai_colour(&mut self, _persona: &str, line: &str, asked_at: Ticks) -> bool {
        // Delivery can wait behind speech after the answer arrives. Recheck the facts' age and the race, not just
        // the state at receipt: an actual event in between makes this a story about the wrong moment.
        let now = self.now();
        if clock::seconds(now - asked_at) >= AI_COLOUR_WAIT
            || !self.race_running
            || self.race_over
            || self.final_lap_said
            || clock::seconds(now - self.last_fred) < self.quiet_for()
            || self.moments.iter().any(|m| m.priority >= 2)
        {
            return false;
        }
        if !self.fred("ai_colour", line.to_string(), None) {
            return false;
        }
        self.log_ai(&format!("Fred: spoken: {line}"));
        true
    }

    /// The race as it stands, for the AI: the first five and the two cars either side of the player, with the gap
    /// to the car ahead (only when it's a real gap: not a lapped car), pit stops and classes. Names as Fred says
    /// them: the player by the chosen name, the others by their surname unless two share it.
    pub(super) fn race_facts_now(&mut self) -> Option<RaceFacts> {
        let field = self.field();
        if field.len() < 2 || !self.has_race_leader() {
            return None;
        }
        let tracker = self.tracker.clone()?;
        let count = field.len();
        let mut picked: BTreeSet<usize> = (0..count.min(5)).collect();
        // Every class deserves coverage, even when its leaders are well outside the overall top five.
        let mut classes: Vec<&str> = Vec::new();
        for d in field.iter() {
            if !classes.contains(&d.class.as_str()) {
                classes.push(&d.class);
            }
        }
        for cls in classes.into_iter().take(4) {
            for i in (0..count).filter(|i| field[*i].class == cls).take(2) {
                picked.insert(i);
            }
        }
        let mut me: Option<usize> = None;
        for (i, d) in field.iter().enumerate() {
            if d.is_player {
                me = Some(i);
            }
        }
        if let Some(me) = me {
            for i in me.saturating_sub(2)..=(count - 1).min(me + 2) {
                picked.insert(i);
            }
        }
        for offset in 0..2 {
            if picked.len() >= 18 {
                break;
            }
            let i = (self.narrative_turn * 7 + offset + count as i32 / 2) % count as i32;
            picked.insert(i as usize);
        }
        let multi = self.multiclass();
        let cars: Vec<RaceCar> = picked
            .iter()
            .map(|&i| {
                let d = &field[i];
                let gap = if i > 0 {
                    tracker.gap_between(&field[i - 1].name, &d.name)
                } else {
                    None
                };
                RaceCar {
                    position: d.position,
                    class_position: if multi { d.class_position } else { 0 },
                    name: self.booth_name(&d.name),
                    car_class: if multi && !d.class.is_empty() {
                        Some(d.class.replace('_', " "))
                    } else {
                        None
                    },
                    gap_ahead_s: gap
                        .filter(|g| *g >= 0.0 && *g < 60.0)
                        .map(|g| text::round_digits(g, 1)),
                    in_pit: d.in_pit,
                    pit_stops: d.pit_stops,
                    is_player: d.is_player,
                    completed_laps: d.laps_completed,
                    recent_pace_seconds: d
                        .pace
                        .filter(|pace| pace.is_finite() && *pace > 0.0)
                        .map(|pace| text::round_digits(pace, 2)),
                }
            })
            .collect();
        let player = match me {
            Some(me) => self.booth_name(&field[me].name),
            None => {
                let chosen = self.player_spoken_name.trim();
                if !chosen.is_empty() {
                    chosen.to_string()
                } else {
                    self.player.clone()
                }
            }
        };
        let angle =
            NARRATIVE_ANGLES[self.narrative_turn as usize % NARRATIVE_ANGLES.len()].to_string();
        self.narrative_turn += 1;
        Some(RaceFacts {
            track: self.track_short.clone(),
            leader_lap: (self.leader_laps + 1).max(1),
            total_laps: if self.laps_in_event > 1 {
                self.laps_in_event
            } else {
                0
            },
            field_size: count as i32,
            player,
            cars,
            replay: self.replay_viewing,
            elapsed_seconds: self.race_elapsed,
            remaining_seconds: self.race_remaining,
            rain_density: self.race_rain,
            track_temperature: self.race_track_temperature,
            recent_events: self.race_events.iter().cloned().collect(),
            recent_commentary: self.recent_lines.iter().cloned().collect(),
            background: self.history_facts.iter().take(4).cloned().collect(),
            angle,
        })
    }

    /// A name as the booth writes it down: the player by the chosen name, the others by their surname unless two
    /// share it. (Unlike `name` it does not count as a mention.)
    pub(super) fn booth_name(&self, full: &str) -> String {
        let full = full.trim();
        if !self.player.is_empty() && eq_ignore_case(full, self.player.trim()) {
            let chosen = self.player_spoken_name.trim();
            return if !chosen.is_empty() {
                chosen.to_string()
            } else {
                full.to_string()
            };
        }
        let surname = Self::surname(full);
        if self
            .field()
            .iter()
            .any(|d| d.name.trim() != full && Self::surname(&d.name) == surname)
        {
            full.to_string()
        } else {
            surname
        }
    }
}
