//! Port of `RaceCommentary.cs`, "Het veld": what the tracker reports of the field (passes, fights, fastest laps,
//! retirements, pit stops, incidents), the order of the race in turn, and the timesheet.

use pitcrew_core::coaching::speech_topics::SpeechTopics;
use pitcrew_core::models::SessionState;

use super::clock::{self, Ticks};
use super::race::late;
use super::race_commentary::{Deliver, RaceCommentary};
use super::speaking::{Arg, EdReply};
use super::stand_ins::*;
use super::text::round_even;

const BATTLE_AGAIN: f64 = 200.0;
const PLAYER_CHECKIN_GAP: f64 = 300.0;
/// One incident of the player is one story for this long (seconds), whoever saw it: his telemetry or the field's.
const PLAYER_INCIDENT_ONCE: f64 = 60.0;
/// Collision lines (crash, contact) at least this far apart (seconds).
const INCIDENTS_APART: f64 = 10.0;

fn who(name: &str) -> Arg {
    Arg::Who(name.to_string())
}

impl RaceCommentary {
    pub(super) fn overtake_in_field(&mut self, e: &OvertakeEvent) {
        if !self.is_race() {
            return;
        }
        // A place handed over by a spin, a crash, a car slowing or a car in the pit lane is no move on that car. A
        // lead handed over this way is still called, as an inherited lead.
        let why = self
            .tracker
            .as_ref()
            .and_then(|t| t.why_lost_place(&e.passed_name));
        if matches!(
            why.as_deref(),
            Some("pit" | "contact" | "incident" | "slow")
        ) {
            return;
        }

        // The lead of the race is P1 of the class in front; P1 of another class is the lead of that class.
        let lead = e.new_position == 1 && (e.class.is_empty() || e.class == self.top_class());
        let priority = if lead {
            8
        } else if e.new_position == 1 {
            6
        } else if e.new_position <= 3 {
            5
        } else {
            4
        };
        let routine = !lead && e.new_position > 5;
        if lead {
            self.lead_explained = e.overtaker_name.clone();
        }

        self.add(
            &format!("overtake:{}", e.overtaker_name),
            priority,
            routine,
            12.0,
            Deliver::Overtake {
                e: e.clone(),
                lead,
                routine,
            },
            0.0,
            None,
        );
    }

    pub(super) fn say_overtake(&mut self, e: &OvertakeEvent, lead: bool, routine: bool) -> bool {
        // In the midfield at most one pass every 20 s.
        if routine && !self.cooldown("overtake_mid", 20.0) {
            return false;
        }
        // Still so? Otherwise it is no news any more.
        let a = self.tracker.as_ref().and_then(|t| t.get(&e.overtaker_name));
        let b = self.tracker.as_ref().and_then(|t| t.get(&e.passed_name));
        if let (Some(a), Some(b)) = (&a, &b) {
            if Self::rank(a) > Self::rank(b) {
                return false;
            }
        }

        let overtaker = who(&e.overtaker_name);
        let passed = who(&e.passed_name);
        let pos = Arg::Pos(e.new_position, e.class.clone());
        let text = if lead {
            self.line("lead_change", &[overtaker.clone(), passed.clone()])
        } else {
            self.line(
                "overtake",
                &[overtaker.clone(), passed.clone(), pos.clone()],
            )
        };
        let ed = match Self::plausible(e.pace_delta) {
            Some(p) if p >= 0.2 => self.ed(
                if lead { 0.9 } else { 0.6 },
                "overtake_pace_ed",
                vec![overtaker, passed, Arg::Secs(p)],
            ),
            _ => self.ed(
                if lead { 0.9 } else { 0.4 },
                if lead {
                    "lead_change_ed"
                } else {
                    "overtake_ed"
                },
                vec![overtaker, passed, pos],
            ),
        };
        let text = self.at_corner(text, e.lap_distance);
        if !self.fred(if lead { "lead_change" } else { "overtake" }, text, ed) {
            return false;
        }
        // The 20 s above never held: the line is remembered as "overtake", and nothing wrote "overtake_mid"
        if routine {
            let now = self.now();
            self.said_at.insert("overtake_mid".to_string(), now);
        }
        true
    }

    pub(super) fn battle_in_field(&mut self, e: &BattleEvent) {
        if self.race_over {
            return;
        }
        let front = e.position == 1;
        let priority = if front { 5 } else { 3 }; // the player's battle weighs what any battle weighs
                                                  // Fights in the midfield not one after another: more happens in the race.
        self.add(
            &format!("battle:{}", e.driver2_name),
            priority,
            !front,
            20.0,
            Deliver::Battle {
                e: e.clone(),
                front,
            },
            0.0,
            None,
        );
    }

    /// A fight, with the gap as it is now. The second sentence says who is quicker, or how long it has lasted.
    pub(super) fn speak_battle(
        &mut self,
        ahead: &str,
        behind: &str,
        laps: i32,
        pace_delta: Option<f32>,
    ) -> bool {
        let Some(tracker) = self.tracker.clone() else {
            return false;
        };
        let (Some(a), Some(b)) = (tracker.get(ahead), tracker.get(behind)) else {
            return false;
        };
        if Self::rank(&b) != Self::rank(&a) + 1 || a.class != b.class || a.in_pit || b.in_pit {
            return false;
        }
        let gap = match tracker.gap_between(ahead, behind) {
            Some(gap) if gap <= 1.0 => gap,
            _ => return false,
        };

        // The same fight not again and again: only once time has passed.
        let pair = format!("{}|{}|{}", ahead, behind, Self::rank(&a));
        if let Some(said) = self.battle_said.get(&pair) {
            if clock::seconds(self.now() - *said) < BATTLE_AGAIN {
                return false;
            }
        }

        let wa = who(ahead);
        let wb = who(behind);
        let ed: Option<EdReply> = match pace_delta {
            Some(p) if p >= 0.15 => self.ed(
                0.6,
                "battle_faster_ed",
                vec![wb.clone(), wa.clone(), Arg::Secs(p)],
            ),
            Some(q) if q <= -0.15 => self.ed(
                0.6,
                "battle_holding_ed",
                vec![wa.clone(), wb.clone(), Arg::Secs(-q)],
            ),
            _ if laps >= 2 => self.ed(
                0.5,
                "battle_laps_ed",
                vec![wa.clone(), wb.clone(), Arg::Int(laps)],
            ),
            _ => self.ed(
                0.3,
                "battle_ed",
                vec![wa.clone(), wb.clone(), self.pos_of(&a)],
            ),
        };
        let text = self.line("battle", &[wa, wb, self.pos_of(&a), Arg::Secs(gap)]);
        if !self.fred("battle", text, ed) {
            return false;
        }
        let now = self.now();
        self.battle_said.insert(pair, now);
        true
    }

    /// A driver's place as it is said: in the class in a multiclass race.
    pub(super) fn pos_of(&self, d: &Driver) -> Arg {
        if self.multiclass() {
            Arg::Pos(Self::rank(d), d.class.clone())
        } else {
            Arg::Pos(d.position, String::new())
        }
    }

    pub(super) fn fastest_lap(&mut self, e: &FastestLapEvent) {
        if e.is_player {
            self.moments.retain(|m| m.key != "player-pb");
        }
        if self.race_over {
            return;
        }

        // The fastest lap of another class than the one in front (a GT4 record is never the race record).
        if !e.class.is_empty() {
            if !self.is_race() {
                return;
            }
            self.add(
                &format!("fastest:{}", e.class),
                3,
                true,
                30.0,
                Deliver::FastestClass { e: e.clone() },
                0.0,
                None,
            );
            return;
        }

        let qualify = self.session == SessionState::Qualify;
        let trigger = if self.is_race() {
            "fastest_lap"
        } else if qualify {
            "provisional_pole"
        } else {
            "timesheet_top"
        };
        let priority = if self.is_race() {
            4
        } else if qualify {
            7
        } else {
            3
        };
        let routine = !qualify;

        self.add(
            "fastest",
            priority,
            routine,
            30.0,
            Deliver::Fastest {
                e: e.clone(),
                trigger: trigger.to_string(),
                routine,
            },
            0.0,
            None,
        );
    }

    pub(super) fn say_fastest(
        &mut self,
        e: &FastestLapEvent,
        trigger: &str,
        routine: bool,
    ) -> bool {
        // In the race the fastest lap is a side matter: not every improvement.
        if self.is_race() && !self.cooldown(trigger, 90.0) {
            return false;
        }
        let driver = who(&e.driver_name);
        let mut ed: Option<EdReply> = None;
        // More than two seconds quicker: the old time was no real mark (an out lap, the first lap).
        if e.previous_time > 0.0
            && e.previous_time > e.lap_time
            && e.previous_time - e.lap_time <= 2.0
        {
            let better = Arg::Secs(e.previous_time - e.lap_time);
            ed = if e.previous_driver == e.driver_name {
                self.ed(0.5, "fastest_lap_own_ed", vec![driver.clone(), better])
            } else {
                self.ed(
                    if routine { 0.5 } else { 0.9 },
                    "fastest_lap_ed",
                    vec![driver.clone(), better, who(&e.previous_driver)],
                )
            };
        }
        let text = self.line(trigger, &[driver, Arg::Lap(e.lap_time)]);
        self.fred(trigger, text, ed)
    }

    pub(super) fn retired(&mut self, e: &DriverEvent) {
        if !self.is_race() {
            return;
        }
        if e.position == 1 {
            if let Some(next) = self.field().iter().find(|d| d.name != e.driver_name) {
                self.lead_explained = next.name.clone();
            }
        }
        self.add(
            &format!("retired:{}", e.driver_name),
            8,
            false,
            40.0,
            Deliver::Retired { e: e.clone() },
            0.0,
            None,
        );
    }

    pub(super) fn say_retired(&mut self, e: &DriverEvent) -> bool {
        // When the leader retired, the second sentence says who inherits the lead.
        let field = self.field();
        let leader = field
            .iter()
            .find(|d| d.position == 1 && d.name != e.driver_name);
        let ed = match leader {
            Some(leader) if e.position == 1 => self.ed(
                1.0,
                "retired_leader_ed",
                vec![who(&e.driver_name), who(&leader.name)],
            ),
            _ => self.ed(
                0.8,
                "retired_ed",
                vec![who(&e.driver_name), Arg::Pos(e.position, e.class.clone())],
            ),
        };
        let text = self.line(
            "driver_retired",
            &[who(&e.driver_name), Arg::Pos(e.position, e.class.clone())],
        );
        self.fred("driver_retired", text, ed)
    }

    pub(super) fn pitting_in_field(&mut self, e: &DriverEvent) {
        if self.race_over {
            return;
        }
        let front = e.position <= 3;
        let pos = Arg::Pos(e.position, e.class.clone());
        // The leader's stop first and kept a little longer: when P1 and P2 came in a second apart, the leader's
        // moment ran out while Fred called P2's.
        let priority = if e.position == 1 {
            6
        } else if front {
            5
        } else {
            3
        };
        self.add(
            &format!("pit:{}", e.driver_name),
            priority,
            !front,
            if front { 25.0 } else { 15.0 },
            Deliver::plain(
                "driver_pitting_other",
                vec![late(who(&e.driver_name)), late(pos.clone())],
                Some((
                    if front { 0.6 } else { 0.3 },
                    "pit_other_ed",
                    vec![late(who(&e.driver_name)), late(pos)],
                )),
            ),
            0.0,
            Some(SpeechTopics::pit_in(&e.driver_name)),
        );
    }

    pub(super) fn left_pits_in_field(&mut self, e: &DriverEvent) {
        if self.race_over || e.position > 6 {
            return;
        }
        self.add(
            &format!("pit:{}", e.driver_name),
            2,
            true,
            12.0,
            Deliver::plain(
                "pit_exit_other",
                vec![
                    late(who(&e.driver_name)),
                    late(Arg::Pos(e.position, e.class.clone())),
                ],
                None,
            ),
            0.0,
            Some(SpeechTopics::pit_out(&e.driver_name)),
        );
    }

    pub(super) fn incident(&mut self, e: &IncidentEvent) {
        // The player's own was just said (contact, off the track). His own incident counts once in a minute,
        // whichever of the two saw it first. The tracker can have the player's car without his name: then the place
        // tells it is him.
        let is_player = e.is_player
            || (!self.player.is_empty() && e.driver_name == self.player)
            || (e.driver_name.trim().is_empty() && e.position > 0 && e.position == self.position);
        if (is_player || e.other_is_player)
            && clock::seconds(self.now() - self.last_player_event) < PLAYER_INCIDENT_ONCE
        {
            return;
        }
        if is_player || e.other_is_player {
            self.last_player_event = self.now();
        }
        self.last_incident = Some((e.driver_name.clone(), e.position, self.now()));

        let driver = if is_player {
            self.me()
        } else {
            who(&e.driver_name)
        };
        let pos = Arg::Pos(e.position, e.class.clone());

        // Crashes and contact are the action: above every overtake but the lead, said by name, with the corner.
        if e.kind == "crash" || e.kind == "contact" {
            // On a PitCrew server the server knows for sure; its report comes through the server's events.
            if e.kind == "contact" && self.server_feed_active() {
                return;
            }
            let other = if e.other_is_player {
                self.me()
            } else {
                who(&e.other_name)
            };
            let crash = e.kind == "crash";
            let trigger = if crash {
                "incident_crash"
            } else {
                "incident_contact"
            };
            self.add(
                &format!("incident:{}", e.driver_name),
                if crash { 9 } else { 8 },
                false,
                12.0,
                Deliver::Collision {
                    e: e.clone(),
                    who: driver,
                    other,
                    pos,
                    crash,
                    trigger: trigger.to_string(),
                },
                0.0,
                None,
            );
            return;
        }

        // In qualifying the position is a place on the timesheet: then it is about the lap that is lost, not about
        // the place.
        let single = if !self.is_race() {
            "quali_incident"
        } else {
            match e.kind.as_str() {
                "spin" => "incident_spin",
                "moment" => "incident_moment",
                "slowing" => "incident_slowing",
                _ => "incident_dropped",
            }
        };
        let ed_trigger = if !self.is_race() {
            "quali_incident_ed"
        } else if e.kind == "moment" {
            "incident_moment_ed"
        } else {
            "incident_ed"
        };
        let priority = if e.kind == "spin" { 7 } else { 6 };
        // The player by name: the tracker can lack it for the player's own car.
        let args = vec![late(driver), late(pos)];
        let ed = Some((0.6, ed_trigger, args.clone()));
        let deliver = if e.lap_distance >= 0.0 {
            Deliver::plain_at(single, args, e.lap_distance, ed)
        } else {
            Deliver::plain(single, args, ed)
        };
        self.add(
            &format!("incident:{}", e.driver_name),
            priority,
            false,
            10.0,
            deliver,
            0.0,
            None,
        );
    }

    pub(super) fn say_collision(
        &mut self,
        e: &IncidentEvent,
        driver: Arg,
        other: Arg,
        pos: Arg,
        crash: bool,
        trigger: &str,
    ) -> bool {
        // One collision line at a time: a pile-up comes out of the tracker as a row of contacts, one per tick. The
        // crash, with its count, goes first.
        if !self.cooldown("incident_any", INCIDENTS_APART) {
            return false;
        }
        let text = if crash {
            self.line(trigger, &[driver.clone(), other.clone(), Arg::Int(e.count)])
        } else {
            self.line(trigger, &[driver.clone(), other.clone(), pos])
        };
        let text = if e.lap_distance >= 0.0 {
            self.at_corner(text, e.lap_distance)
        } else {
            text
        };
        let ed = self.ed(0.7, &format!("{trigger}_ed"), vec![driver, other]);
        if !self.fred(trigger, text, ed) {
            return false;
        }
        let now = self.now();
        self.said_at.insert("incident_any".to_string(), now);
        true
    }

    /// The order, in turn: the head of the race, the closest fight, where the player runs, and who won the most
    /// places. So the whole field comes up, and not the same three names every time.
    pub(super) fn watch_race_update(&mut self, now: Ticks) {
        if !self.race_running
            || self.race_over
            || !self.has_field()
            || !self.has_race_leader()
            || self.leader_laps < 1
        {
            return;
        }
        if clock::seconds(now - self.last_update) < self.race_update_interval() {
            return;
        }
        if self.moments.iter().any(|m| m.key == "update") {
            return;
        }

        self.add("update", 2, true, 20.0, Deliver::RaceUpdate, 0.0, None);
    }

    /// Not the same picture again soon: the race-order lines say what changed. A key is the picture (who, where,
    /// the gap to the second); the same key within `seconds` is skipped, and the next kind of line in turn is tried.
    fn new_story(&mut self, key: String, seconds: f64) -> bool {
        let now = self.now();
        if let Some(at) = self.stories_told.get(&key) {
            if clock::seconds(now - *at) < seconds {
                return false;
            }
        }
        if self.stories_told.len() > 256 {
            self.stories_told
                .retain(|_, at| clock::minutes(now - *at) <= 10.0);
        }
        self.stories_told.insert(key, now);
        true
    }

    /// The next of the race-order lines in turn (front, closest battle, the player, another class, the mover).
    pub(super) fn say_race_update(&mut self) -> bool {
        if !self.has_field() || !self.has_race_leader() {
            return false;
        }
        for i in 0..5 {
            let kind = (self.update_turn + i) % 5;
            let said = match kind {
                0 => self.update_front(),
                1 => self.update_closest_battle(),
                // Where the player runs is a story of its own while he is in the first five. Further back he is one
                // of the field: a look at him once in five minutes at most, instead of every third race update.
                2 => {
                    ((1..=5).contains(&self.player_rank)
                        || self.cooldown("player_checkin", PLAYER_CHECKIN_GAP))
                        && self.update_player()
                        && self.player_checked_in()
                }
                3 => self.update_class_leader(),
                _ => self.update_mover(),
            };
            if !said {
                continue;
            }
            self.update_turn = kind + 1;
            self.last_update = self.now();
            return true;
        }
        false
    }

    fn player_checked_in(&mut self) -> bool {
        let now = self.now();
        self.said_at.insert("player_checkin".to_string(), now);
        true
    }

    fn update_front(&mut self) -> bool {
        let f = self.field();
        if f.len() < 3 || !self.has_race_leader() {
            return false;
        }
        let Some(tracker) = self.tracker.clone() else {
            return false;
        };
        let leader = who(&f[0].name);
        let second = who(&f[1].name);
        let gap = tracker.gap_between(&f[0].name, &f[1].name);
        // The same front three again only once the gap moved a second or more: rounded into the key, 0.52 and 0.4 s
        // fell on either side of a whole second, and the opening lap had the same picture twice in 18 s
        let moved = matches!((gap, self.front_gap_said), (Some(gm), Some(said)) if (gm - said).abs() >= 1.0);
        if !self.new_story(
            format!("front:{}:{}:{}", f[0].name, f[1].name, f[2].name),
            if moved { 0.0 } else { 120.0 },
        ) {
            return false;
        }
        self.front_gap_said = gap;
        let Some(g) = gap else {
            let text = self.line("race_update_plain", &[leader, second, who(&f[2].name)]);
            return self.fred("race_update", text, None);
        };

        let ed: Option<EdReply> = match &self.last_lead_gap {
            Some((prev_leader, prev_second, prev_gap))
                if *prev_leader == f[0].name && *prev_second == f[1].name =>
            {
                let change = g - *prev_gap;
                if change <= -0.5 {
                    self.ed(
                        0.8,
                        "race_update_closing_ed",
                        vec![second.clone(), Arg::Secs(-change), leader.clone()],
                    )
                } else if change >= 0.5 {
                    self.ed(
                        0.8,
                        "race_update_growing_ed",
                        vec![leader.clone(), Arg::Secs(change), second.clone()],
                    )
                } else {
                    self.ed(
                        0.4,
                        "race_update_steady_ed",
                        vec![leader.clone(), second.clone()],
                    )
                }
            }
            _ => {
                if f[0].laps_led > 1 {
                    self.ed(
                        0.5,
                        "race_update_ed",
                        vec![leader.clone(), Arg::Int(f[0].laps_led)],
                    )
                } else {
                    None
                }
            }
        };
        self.last_lead_gap = Some((f[0].name.clone(), f[1].name.clone(), g));
        let text = self.line(
            "race_update",
            &[leader, second, Arg::Secs(g), who(&f[2].name)],
        );
        self.fred("race_update", text, ed)
    }

    /// In a multiclass race, in turn: who leads one of the other classes, and by how much. Without this Fred only
    /// ever talked about the class in front, and the GT4 race did not exist.
    fn update_class_leader(&mut self) -> bool {
        let Some(tracker) = self.tracker.clone() else {
            return false;
        };
        if !self.multiclass() {
            return false;
        }
        let top = self.top_class();
        let others: Vec<String> = tracker
            .classes()
            .into_iter()
            .filter(|c| *c != top)
            .collect();
        if others.is_empty() {
            return false;
        }
        let turn = self.class_turn;
        self.class_turn += 1;
        let cls = others[turn.rem_euclid(others.len() as i32) as usize].clone();
        let f: Vec<Driver> = self
            .class_field(&cls)
            .into_iter()
            .filter(|d| !d.finished)
            .collect();
        if f.len() < 2 {
            return false;
        }
        let gap = tracker.gap_between(&f[0].name, &f[1].name);
        let rounded = match gap {
            Some(g) => float_text(round_even(g)),
            None => "-1".to_string(),
        };
        if !self.new_story(
            format!("class:{}:{}:{}:{}", cls, f[0].name, f[1].name, rounded),
            120.0,
        ) {
            return false;
        }
        let text = match gap {
            Some(g) if g < 60.0 => self.line(
                "race_update_class",
                &[
                    who(&f[0].name),
                    who(&f[1].name),
                    Arg::Secs(g),
                    Arg::Text(cls),
                ],
            ),
            _ => self.line(
                "race_update_class_plain",
                &[who(&f[0].name), who(&f[1].name), Arg::Text(cls)],
            ),
        };
        self.fred("race_update_class", text, None)
    }

    fn update_closest_battle(&mut self) -> bool {
        let Some(tracker) = self.tracker.clone() else {
            // the C# reads the tracker without a check here; with no tracker there is no field to talk about
            return false;
        };
        // Same class only: a GT4 one second behind an LMDh in the overall order is traffic, not a fight.
        let mut f: Vec<Driver> = self
            .field()
            .iter()
            .filter(|d| !d.in_pit && !d.finished)
            .cloned()
            .collect();
        f.sort_by(|a, b| class_order(&a.class, &b.class).then(Self::rank(a).cmp(&Self::rank(b))));
        let mut pair: Option<(String, String)> = None;
        let mut best = 1.0f32;
        for i in 0..f.len().saturating_sub(1) {
            if f[i + 1].class != f[i].class || Self::rank(&f[i + 1]) != Self::rank(&f[i]) + 1 {
                continue;
            }
            if let Some(g) = tracker.gap_between(&f[i].name, &f[i + 1].name) {
                if g < best {
                    best = g;
                    pair = Some((f[i].name.clone(), f[i + 1].name.clone()));
                }
            }
        }
        let Some((ahead, behind)) = pair else {
            return false;
        };
        let pace = match (
            tracker.get(&ahead).and_then(|d| d.pace),
            tracker.get(&behind).and_then(|d| d.pace),
        ) {
            (Some(pa), Some(pb)) => Self::plausible(Some(pa - pb)),
            _ => None,
        };
        self.speak_battle(&ahead, &behind, 0, pace)
    }

    fn update_player(&mut self) -> bool {
        let field = self.field();
        let Some(me) = field.iter().find(|d| d.is_player) else {
            return false;
        };
        if Self::rank(me) <= 3 || me.finished || me.in_pit {
            return false;
        }

        // The car ahead in his class, not a slower class he is about to lap.
        let ahead = field
            .iter()
            .find(|d| d.class == me.class && Self::rank(d) == Self::rank(me) - 1);
        let gap = ahead.and_then(|a| {
            self.tracker
                .as_ref()
                .and_then(|t| t.gap_between(&a.name, &me.name))
        });
        let rounded = match gap {
            Some(g) => float_text(round_even(g)),
            None => "-1".to_string(),
        };
        let key = format!(
            "player:{}:{}:{}",
            Self::rank(me),
            ahead.map(|a| a.name.as_str()).unwrap_or(""),
            rounded
        );
        if !self.new_story(key, 90.0) {
            return false;
        }
        let text = match (ahead, gap) {
            (Some(ahead), Some(g)) if g < 15.0 => self.line(
                "player_update",
                &[self.me(), self.pos_of(me), who(&ahead.name), Arg::Secs(g)],
            ),
            _ => self.line("player_update_plain", &[self.me(), self.pos_of(me)]),
        };

        let ed: Option<EdReply> = if self.multiclass() {
            None
        } else if me.grid > 0 && me.grid - me.position >= 2 {
            self.ed(
                0.7,
                "player_update_gained_ed",
                vec![
                    self.me(),
                    Arg::Int(me.grid - me.position),
                    Arg::Int(me.grid),
                ],
            )
        } else if me.grid > 0 && me.position - me.grid >= 2 {
            self.ed(
                0.7,
                "player_update_lost_ed",
                vec![
                    self.me(),
                    Arg::Int(me.position - me.grid),
                    Arg::Int(me.grid),
                ],
            )
        } else {
            None
        };
        self.fred("player_update", text, ed)
    }

    fn update_mover(&mut self) -> bool {
        if !self.tracker.as_ref().is_some_and(|t| t.grid_known()) || self.multiclass() {
            return false;
        }
        let field = self.field();
        let mut mover: Option<&Driver> = None;
        for d in field.iter().filter(|d| d.grid > 0) {
            if mover.is_none_or(|m| d.grid - d.position > m.grid - m.position) {
                mover = Some(d);
            }
        }
        let Some(mover) = mover else {
            return false;
        };
        let gained = mover.grid - mover.position;
        if gained < 3 {
            return false;
        }
        if !self.new_story(format!("mover:{}:{}", mover.name, gained), 300.0) {
            return false;
        }
        let text = self.line(
            "mover_update",
            &[who(&mover.name), Arg::Int(gained), Arg::Int(mover.position)],
        );
        let ed = self.ed(
            0.4,
            "mover_ed",
            vec![who(&mover.name), Arg::Int(mover.grid)],
        );
        self.fred("mover_update", text, ed)
    }

    /// Practice and qualifying: the timesheet, now and then.
    pub(super) fn watch_timesheet(&mut self, now: Ticks) {
        if !self.has_field() || self.moments.iter().any(|m| m.key == "update") {
            return;
        }
        let interval = if self.session == SessionState::Qualify {
            180.0
        } else {
            300.0
        };
        if clock::seconds(now - self.last_update) < interval {
            return;
        }

        self.add("update", 2, true, 20.0, Deliver::Timesheet, 0.0, None);
    }

    pub(super) fn say_timesheet(&mut self) -> bool {
        let field = self.field();
        let mut timed: Vec<&Driver> = field.iter().filter(|d| d.best_lap > 0.0).collect();
        timed.sort_by(|a, b| a.best_lap.total_cmp(&b.best_lap));
        if timed.len() < 3 {
            return false;
        }
        let mut text = self.line(
            "timesheet_update",
            &[
                who(&timed[0].name),
                Arg::Lap(timed[0].best_lap),
                who(&timed[1].name),
                Arg::Secs(timed[1].best_lap - timed[0].best_lap),
            ],
        );

        if let Some(mine) = timed.iter().position(|d| d.is_player) {
            if mine >= 2 {
                let more = self.line(
                    "timesheet_player",
                    &[
                        self.me(),
                        Arg::Int(mine as i32 + 1),
                        Arg::Secs(timed[mine].best_lap - timed[0].best_lap),
                    ],
                );
                text = self.join(&[text, more]);
            }
        }

        if !self.fred("timesheet_update", text, None) {
            return false;
        }
        self.last_update = self.now();
        true
    }

    /// More than two seconds a lap is no difference in pace but a problem: no pace analysis then.
    pub(super) fn plausible(pace_delta: Option<f32>) -> Option<f32> {
        pace_delta.filter(|p| p.abs() <= 2.0)
    }
}

/// A float as an interpolated string writes it (the shortest text that reads back as the same float).
pub(super) fn float_text(value: f32) -> String {
    pitcrew_core::dotnet::number::f32_to_string(value)
}
/// `OrderBy(d => d.Class)`: the classes as a culture sorts them, without case first. The order only puts the cars
/// of one class next to each other; which class comes first decides nothing but a tie between two equal gaps.
fn class_order(a: &str, b: &str) -> std::cmp::Ordering {
    a.to_lowercase()
        .cmp(&b.to_lowercase())
        .then_with(|| b.cmp(a))
}
