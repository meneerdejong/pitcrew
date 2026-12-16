//! Port of `RaceCommentary.cs`, "De speler, als een van de coureurs": the player's places, pit stops, offs, contact
//! and laps, said in the third person like any driver's.

use pitcrew_core::models::{PitMode, SessionState, TelemetryData};

use super::clock::{self, Ticks};
use super::race::late;
use super::race_commentary::{Deliver, Late, RaceCommentary};
use super::speaking::{Arg, EdReply};
use super::stand_ins::*;

/// This long between two lines about the player's place. What happens in between becomes one sentence ("three
/// places gained"): the player is one of the drivers, not the only story.
const PLAYER_POSITION_GAP: f64 = 8.0;
/// A new place of the player has to stand this long before Fred reports it.
const PLAYER_POSITION_CONFIRM: f64 = 1.0;
/// From sixth place down the player's place changes are said this far apart (seconds), like any midfield story.
const PLAYER_MIDFIELD_GAP: f64 = 45.0;

/// How the player stands in the race (in the class in a multiclass race), for the coaches' memory.
#[derive(Debug, Clone, PartialEq)]
pub struct PlayerResult {
    pub rank: i32,
    pub grid: i32,
    /// The cars in the race (in the class); `None` when not more than one is known.
    pub field: Option<i32>,
    /// The class, in a multiclass race.
    pub class: Option<String>,
}

fn who(name: &str) -> Arg {
    Arg::Who(name.to_string())
}

impl RaceCommentary {
    /// The player's places, from his own position (works without a list of drivers too). A position only counts
    /// once it has stood for a moment. When he gains more places before it is Fred's turn, that becomes a charge
    /// instead of a row of separate passes.
    pub(super) fn watch_player_position(&mut self, t: &TelemetryData, now: Ticks) {
        if !self.race_running || self.player_finished || t.position <= 0 {
            return;
        }
        // In a multiclass race the place in his class: lapping a GT4 is no place gained, an LMDh lapping a GT3
        // driver none lost.
        let (cls, rank, multi) = Self::player_rank_of(t);
        self.player_field_size = t
            .participants
            .iter()
            .filter(|p| p.is_active && p.race_position > 0 && (!multi || p.car_class == cls))
            .count() as i32;
        self.player_class = cls;
        self.player_class_multi = multi;
        self.player_rank = rank;
        if self.stable_pos == 0 || t.pit_mode != PitMode::None {
            self.stable_pos = rank;
            self.announced_pos = rank;
            self.pass_cause = None;
            self.candidate_pos = 0;
            if t.pit_mode != PitMode::None {
                self.moments.retain(|m| m.key != "player-position");
            }
            return;
        }
        if rank == self.stable_pos {
            self.candidate_pos = 0;
            self.remember_ahead();
            return;
        }
        if rank != self.candidate_pos {
            self.candidate_pos = rank;
            self.candidate_since = now;
            return;
        }
        if clock::seconds(now - self.candidate_since) < PLAYER_POSITION_CONFIRM {
            return;
        }

        let jump = rank - self.stable_pos;
        // Who is at our old place now: we passed him, or he us. (Only used when it stays at one place until Fred
        // says it.)
        self.last_other = self.other_at(t, self.stable_pos);
        if jump < 0 {
            self.note_pass_cause(t, rank, self.stable_pos);
        }
        self.stable_pos = rank;
        self.candidate_pos = 0;

        // A jump of four or more is no overtaking (a restart, the pits, a penalty).
        if jump.abs() > 3 {
            self.announced_pos = rank;
            self.pass_cause = None;
            return;
        }

        let at = t.lap_distance;
        let lead = rank == 1 && (!multi || t.position == 1);
        if lead {
            self.lead_explained = self.player.clone();
        }
        // The player is one of the drivers. His pass weighs what any driver's pass weighs: 8 for the lead, 5 on the
        // podium, otherwise 4. From sixth place down it is routine: it waits for a quiet moment and comes at most
        // once in PLAYER_MIDFIELD_GAP, as one line for the places won and lost in between.
        let priority = if lead {
            8
        } else if rank <= 3 {
            5
        } else {
            4
        };
        let routine = !lead && rank > 5;
        let gap = if routine {
            PLAYER_MIDFIELD_GAP
        } else {
            PLAYER_POSITION_GAP
        };
        let wait = (gap - clock::seconds(now - self.position_said)).max(0.0);
        self.add(
            "player-position",
            priority,
            routine,
            20.0,
            Deliver::PlayerPosition { at },
            if lead { 0.0 } else { wait },
            None,
        );
    }

    /// Who is at this place now (in the player's class in a multiclass race).
    fn other_at(&self, t: &TelemetryData, rank: i32) -> String {
        if !self.player_class_multi {
            return t
                .participants
                .iter()
                .find(|p| p.is_active && p.race_position == rank)
                .map(|p| p.name.clone())
                .unwrap_or_default();
        }
        let mut mine: Vec<_> = t
            .participants
            .iter()
            .filter(|p| p.is_active && p.race_position > 0 && p.car_class == self.player_class)
            .collect();
        mine.sort_by_key(|p| p.race_position);
        if rank >= 1 && rank as usize <= mine.len() {
            mine[rank as usize - 1].name.clone()
        } else {
            String::new()
        }
    }

    /// How the player stands in the race (in the class in a multiclass race), for the coaches' memory; `None`
    /// outside a race or before the first place was seen.
    pub fn player_result(&self) -> Option<PlayerResult> {
        if !self.is_race() || self.player_rank <= 0 {
            return None;
        }
        Some(PlayerResult {
            rank: self.player_rank,
            grid: self.player_grid_rank,
            field: if self.player_field_size > 1 {
                Some(self.player_field_size)
            } else {
                None
            },
            class: if self.player_class_multi {
                Some(self.player_class.clone())
            } else {
                None
            },
        })
    }

    fn remember_ahead(&mut self) {
        self.ahead_of_player.clear();
        for d in self.field().iter() {
            if !d.is_player
                && self.same_class_as_player(d)
                && Self::rank(d) > 0
                && Self::rank(d) < self.stable_pos
            {
                self.ahead_of_player.insert(d.name.clone());
            }
        }
    }

    fn note_pass_cause(&mut self, t: &TelemetryData, new_rank: i32, old_rank: i32) {
        let Some(tracker) = self.tracker.clone() else {
            return;
        };
        // The cars that were ahead and are behind now. Not "whoever is now right behind": when a car spins in
        // front, the car behind passes it too and ends up there, and that one was never passed.
        let mut passed: Vec<String> = self
            .field()
            .iter()
            .filter(|d| {
                !d.is_player && self.ahead_of_player.contains(&d.name) && Self::rank(d) > new_rank
            })
            .map(|d| d.name.clone())
            .collect();
        if passed.is_empty() {
            for r in new_rank + 1..=old_rank {
                let name = self.other_at(t, r);
                if !name.is_empty() {
                    passed.push(name);
                }
            }
        }
        let why = tracker.why_lost_places(&passed);
        if matches!(
            why.as_deref(),
            Some("pit" | "contact" | "incident" | "slow")
        ) || self.pass_cause.is_none()
        {
            if let Some(why) = why {
                self.pass_cause_name = passed
                    .iter()
                    .find(|n| tracker.why_lost_place(n).as_deref() == Some(why.as_str()))
                    .cloned()
                    .unwrap_or_default();
                self.pass_cause = Some(why);
            }
        }
    }

    pub(super) fn player_position_line(&mut self, lap_distance: f32) -> bool {
        let pos = self.stable_pos;
        let gained = self.announced_pos - pos;
        if gained == 0 {
            return false;
        }

        let me = self.me();
        // On balance one place: the car passed is behind the player now, the passer ahead. (After a few swaps that
        // is not necessarily who swapped last.) In his own class.
        let field = self.field();
        let other_name = match gained {
            1 => field
                .iter()
                .find(|d| self.same_class_as_player(d) && Self::rank(d) == pos + 1)
                .map(|d| d.name.clone())
                .unwrap_or_else(|| self.last_other.clone()),
            -1 => field
                .iter()
                .find(|d| self.same_class_as_player(d) && Self::rank(d) == pos - 1)
                .map(|d| d.name.clone())
                .unwrap_or_else(|| self.last_other.clone()),
            _ => self.last_other.clone(),
        };
        let place = self.player_pos(pos);
        let mut other = if !other_name.is_empty() {
            who(&other_name)
        } else if gained > 0 {
            Arg::Text(self.lines.text("speech.car_ahead", &[]))
        } else {
            Arg::Text(self.lines.text("speech.car_behind", &[]))
        };
        let trigger: String;
        let text: String;
        let mut ed: Option<EdReply> = None;
        let pace = self.pace_delta_with(&other_name);
        let cause = if gained > 0 {
            self.pass_cause.clone()
        } else {
            None
        };
        // A place handed over (a spin, a crash, a car in trouble or in the pits) is no "beautiful move up the
        // inside".
        let gift = match cause.as_deref() {
            Some("pit") => Some("pit"),
            Some("incident" | "slow") => Some("trouble"),
            Some("contact") => Some("contact"),
            _ => None,
        };

        if let (Some(gift), 1) = (gift, gained) {
            // The car the reason belongs to: the one that spun or pitted, not whoever is behind now.
            if !self.pass_cause_name.is_empty() {
                other = who(&self.pass_cause_name);
            }
            trigger = format!("position_gained_{gift}");
            text = self.line(&trigger, &[other.clone(), place, me.clone()]);
            ed = if gift == "contact" {
                self.ed(0.6, "position_gained_contact_ed", vec![me, other])
            } else {
                None
            };
        } else if let (Some(gift), true) = (gift, gained >= 2) {
            trigger = if gift == "pit" {
                "player_charge_pits"
            } else {
                "player_charge_gift"
            }
            .to_string();
            text = self.line(&trigger, &[me, place, Arg::Int(gained)]);
        } else if gained == 1
            && pos == 1
            && (!self.player_class_multi || self.player_class == self.top_class())
        {
            trigger = "lead_change".to_string();
            let line = self.line("lead_change", &[me.clone(), other.clone()]);
            text = self.at_corner(line, lap_distance);
            ed = self.ed(0.9, "lead_change_ed", vec![me, other, Arg::Int(pos)]);
        } else if gained == 1 {
            trigger = if cause.as_deref() == Some("battle") {
                "position_gained_battle"
            } else {
                "position_gained"
            }
            .to_string();
            let line = self.line(&trigger, &[other.clone(), place.clone(), me.clone()]);
            text = self.at_corner(line, lap_distance);
            ed = match pace {
                Some(p) if p >= 0.2 => {
                    self.ed(0.6, "overtake_pace_ed", vec![me, other, Arg::Secs(p)])
                }
                _ => self.ed(0.4, "overtake_ed", vec![me, other, place]),
            };
        } else if gained >= 2 {
            trigger = "player_charge".to_string();
            text = self.line("player_charge", &[me.clone(), place, Arg::Int(gained)]);
            let grid = if self.player_class_multi {
                self.player_grid_rank
            } else {
                self.field()
                    .iter()
                    .find(|d| d.is_player)
                    .map(|d| d.grid)
                    .unwrap_or(0)
            };
            if grid > 0 && grid - pos >= 3 {
                ed = self.ed(
                    0.7,
                    "player_charge_ed",
                    vec![me, Arg::Int(grid - pos), Arg::Int(grid)],
                );
            }
        } else if gained == -1 {
            trigger = "position_lost".to_string();
            let line = self.line("position_lost", &[other.clone(), place, me.clone()]);
            text = self.at_corner(line, lap_distance);
            ed = match pace {
                Some(p) if p <= -0.2 => {
                    self.ed(0.6, "overtake_pace_ed", vec![other, me, Arg::Secs(-p)])
                }
                _ => self.ed(
                    0.4,
                    "overtake_ed",
                    vec![other, me, self.player_pos(pos - 1)],
                ),
            };
        } else {
            trigger = "player_slide".to_string();
            text = self.line("player_slide", &[me, place, Arg::Int(-gained)]);
        }

        if !self.fred(&trigger, text, ed) {
            return false;
        }
        self.announced_pos = pos;
        self.position_said = self.now();
        self.pass_cause = None;
        true
    }

    fn same_class_as_player(&self, d: &Driver) -> bool {
        !self.player_class_multi || d.class == self.player_class
    }

    /// How much quicker a lap the player is than another (positive: the player).
    fn pace_delta_with(&self, other: &str) -> Option<f32> {
        let tracker = self.tracker.as_ref()?;
        if other.is_empty() {
            return None;
        }
        let field = self.field();
        let me = field.iter().find(|d| d.is_player);
        let them = tracker.get(other);
        match (me.and_then(|d| d.pace), them.and_then(|d| d.pace)) {
            (Some(mine), Some(theirs)) => Self::plausible(Some(theirs - mine)),
            _ => None,
        }
    }

    pub(super) fn watch_player_pit(&mut self, t: &TelemetryData) {
        let mode = t.pit_mode;
        if self.race_running && !self.player_finished {
            if self.last_pit_mode == PitMode::None
                && matches!(mode, PitMode::DrivingIntoPits | PitMode::InPit)
            {
                let pos = self.player_pos(Self::player_rank_of(t).1);
                self.add(
                    "player-pit",
                    5,
                    false,
                    12.0,
                    Deliver::plain(
                        "pit_entry",
                        vec![Late::Me, late(pos.clone())],
                        Some((0.5, "pit_entry_ed", vec![Late::Me, late(pos)])),
                    ),
                    0.0,
                    None,
                );
            } else if matches!(
                self.last_pit_mode,
                PitMode::InPit | PitMode::DrivingOutOfPits
            ) && mode == PitMode::None
            {
                self.add(
                    "player-pit",
                    5,
                    false,
                    15.0,
                    Deliver::plain(
                        "pit_exit",
                        vec![Late::Me, Late::PlayerPos],
                        Some((0.4, "pit_exit_ed", vec![Late::Me, Late::PlayerPos])),
                    ),
                    0.0,
                    None,
                );
            }
        }
        self.last_pit_mode = mode;
    }

    /// Off the track and stalling: the player, by name like the rest.
    pub(super) fn watch_player_on_track(&mut self, t: &TelemetryData, now: Ticks) {
        let in_pit = t.pit_mode != PitMode::None;

        // An off is the flag going from valid to invalid at speed. AMS2 has the lap invalid from the first frame of
        // a race (the run to the line from the grid): the first frame only sets the state, and a car standing on
        // the grid after a restart is no off.
        if t.lap_invalidated
            && self.prev_lap_valid == Some(true)
            && !in_pit
            && t.speed > 10.0
            && is_racing_session(t)
            && clock::seconds(now - self.last_player_event) >= 20.0
            && self.cooldown("off_track", 60.0)
        {
            self.last_player_event = now;
            self.last_player_kind = "off".to_string();
            let at = t.lap_distance;
            let race = self.is_race();
            self.add(
                "player-off",
                if race { 4 } else { 3 },
                !race,
                8.0,
                Deliver::plain_at(
                    "off_track",
                    vec![Late::Me],
                    at,
                    Some((0.3, "off_track_ed", vec![Late::Me])),
                ),
                0.0,
                None,
            );
        }
        self.prev_lap_valid = Some(!t.lap_invalidated);

        // Stopped dead with the engine off. Not a restart or a jump back to the grid: the car is moved there in one
        // frame with its engine running, and Assetto Corsa gives no engine flag at all. So the revs must be down
        // too, and the car must not have jumped.
        let pos = (t.world_position[0], t.world_position[2]);
        let jumped = (pos.0 - self.last_pos.0).abs() + (pos.1 - self.last_pos.1).abs() > 20.0;
        self.last_pos = pos;
        if t.speed < 1.0
            && self.last_speed > 30.0
            && !t.engine_active()
            && t.rpm < 300.0
            && !jumped
            && !self.stall_said
            && !in_pit
        {
            self.stall_said = true;
            self.last_player_event = now;
            self.add(
                "player-stall",
                6,
                false,
                10.0,
                Deliver::plain(
                    "stall",
                    vec![Late::Me],
                    Some((0.5, "stall_ed", vec![Late::Me])),
                ),
                0.0,
                None,
            );
        }
        if t.speed > 10.0 {
            self.stall_said = false;
        }
        self.last_speed = t.speed;
    }

    /// The player's own off or spin, as `RaceAwareness` sees it ("spin", "off_slow": off and slow, "off"): Fred
    /// calls it like anyone else's, by name and with the place. The game's lap-invalid flag misses most of them.
    /// True when Fred has it to say.
    pub fn player_incident(&mut self, kind: &str, lap_distance: f32) -> bool {
        let session_ok = if self.is_race() {
            self.race_running
        } else {
            matches!(
                self.session,
                SessionState::Practice
                    | SessionState::Test
                    | SessionState::Qualify
                    | SessionState::TimeAttack
            )
        };
        if self.race_over || self.player_finished || !session_ok {
            return false;
        }
        let now = self.now();
        // One line per incident: an off that turns into a spin becomes the spin; anything else within 20 s was
        // already said (contact, the off flag of the lap)
        let upgrade = kind == "spin" && self.last_player_kind != "spin";
        if clock::seconds(now - self.last_player_event) < 20.0 && !upgrade {
            return false;
        }
        self.last_player_event = now;
        self.last_player_kind = kind.to_string();
        let place = if self.player_rank > 0 {
            self.player_rank
        } else {
            self.position
        };
        self.last_incident = Some((self.player.clone(), place, now));

        let pos = self.player_pos(place);
        let at = lap_distance;
        let race = self.is_race();
        let qualify = self.session == SessionState::Qualify;
        if kind == "spin" {
            let trigger = if race {
                "incident_spin"
            } else {
                "quali_incident"
            };
            let ed = if race {
                "incident_ed"
            } else {
                "quali_incident_ed"
            };
            // The qualifying answers ("time and tyres are running out in qualifying") not in practice or a warm-up
            let ed_chance = if race || qualify { 0.6 } else { 0.0 };
            let priority = if race {
                7
            } else if qualify {
                5
            } else {
                3
            };
            self.add(
                "player-off",
                priority,
                !race && !qualify,
                10.0,
                Deliver::plain_at(
                    trigger,
                    vec![Late::Me, late(pos.clone())],
                    at,
                    Some((ed_chance, ed, vec![Late::Me, late(pos)])),
                ),
                0.0,
                None,
            );
        } else {
            let slow = kind == "off_slow";
            let priority = if race {
                if slow {
                    6
                } else {
                    4
                }
            } else {
                3
            };
            self.add(
                "player-off",
                priority,
                !race,
                8.0,
                Deliver::plain_at(
                    "off_track",
                    vec![Late::Me],
                    at,
                    Some((if slow { 0.5 } else { 0.3 }, "off_track_ed", vec![Late::Me])),
                ),
                0.0,
                None,
            );
        }
        true
    }

    /// Contact of the player, from the coaching engine's order of precedence (which then has Carlo look at the
    /// damage too). True when Fred said something.
    pub fn player_contact(&mut self, t: &TelemetryData, wall: bool, major: bool) -> bool {
        self.last_player_event = self.now();
        let trigger = match (wall, major) {
            (true, true) => "wall_contact_major",
            (true, false) => "wall_contact_minor",
            (false, true) => "collision_major",
            (false, false) => "collision_minor",
        };
        if !major && !self.cooldown(trigger, 90.0) {
            return false;
        }
        if !self.air.is_clear() {
            return false;
        }

        let mut other = Arg::Text(self.lines.text("speech.car_other", &[]));
        if !wall && t.last_collision_index >= 0 {
            if let Some(p) = t.participants.get(t.last_collision_index as usize) {
                if !p.name.is_empty() {
                    other = who(&p.name);
                }
            }
        }

        let line = self.line(trigger, &[self.me(), other.clone()]);
        let text = self.at_corner(line, t.lap_distance);
        let ed = self.ed(
            if major { 0.8 } else { 0.3 },
            &format!("{trigger}_ed"),
            vec![self.me(), other],
        );
        self.fred(trigger, text, ed)
    }

    /// A lap of the player. In the race the tracker reports the fastest lap (whoever's); in practice and qualifying
    /// Fred names an improvement of the player, with his place on the timesheet.
    pub fn on_player_lap(&mut self, lap_time: f32, is_personal_best: bool) {
        if lap_time <= 0.0 || !is_personal_best {
            return;
        }
        let previous = self.player_best;
        self.player_best = if previous > 0.0 {
            previous.min(lap_time)
        } else {
            lap_time
        };
        if self.is_race() || previous <= 0.0 || lap_time >= previous {
            return;
        }

        let qualifying = self.session == SessionState::Qualify;
        if !self.cooldown("personal_best", 45.0) {
            return;
        }
        self.add(
            "player-pb",
            if qualifying { 5 } else { 3 },
            !qualifying,
            20.0,
            Deliver::PersonalBest { lap_time, previous },
            1.5,
            None,
        );
    }

    pub(super) fn say_personal_best(&mut self, lap_time: f32, previous: f32) -> bool {
        let mut text = self.line("personal_best", &[self.me(), Arg::Lap(lap_time)]);
        if self.has_field() && self.position > 0 {
            let more = self.line(
                "personal_best_position",
                &[self.me(), Arg::Int(self.position)],
            );
            text = self.join(&[text, more]);
        }
        let ed = self.ed(
            0.5,
            "personal_best_ed",
            vec![self.me(), Arg::Secs(previous - lap_time)],
        );
        self.fred("personal_best", text, ed)
    }
}

fn is_racing_session(t: &TelemetryData) -> bool {
    matches!(
        t.session_state,
        SessionState::Practice
            | SessionState::Test
            | SessionState::Qualify
            | SessionState::Race
            | SessionState::TimeAttack
    )
}
