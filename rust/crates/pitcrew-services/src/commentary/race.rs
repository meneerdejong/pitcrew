//! Port of `RaceCommentary.cs`, "De race": the start, the first lap, the last lap and the finish.

use pitcrew_core::models::{RaceState, TelemetryData};

use super::race_commentary::{Deliver, Late, RaceCommentary};
use super::speaking::{Arg, EdReply};
use super::stand_ins::*;

/// When Fred says how the start went: the field is through the first metres, not yet through the first corners.
const START_REPORT_AFTER: f64 = 10.0;

fn who(name: &str) -> Arg {
    Arg::Who(name.to_string())
}

/// `OrderByDescending(key).FirstOrDefault()`: the first of the highest.
fn first_max_by<'a>(
    items: impl IntoIterator<Item = &'a Driver>,
    key: impl Fn(&Driver) -> i32,
) -> Option<&'a Driver> {
    let mut best: Option<&Driver> = None;
    for d in items {
        if best.is_none_or(|b| key(d) > key(b)) {
            best = Some(d);
        }
    }
    best
}

impl RaceCommentary {
    pub(super) fn watch_start(&mut self, t: &TelemetryData) {
        if !self.start_seen
            && self.last_race_state == RaceState::NotStarted
            && t.race_state == RaceState::Racing
        {
            self.start_seen = true;
            self.last_update = self.now();
            self.race_start_at = self.now();
            // A broadcast drops whatever it was saying when the lights go out: a long welcome held the start call
            // until it was too old to say, so the race began without a word.
            self.moments.retain(|m| m.priority >= 9);
            self.air.interrupt("Fred");
            // Ten seconds in: who got away well and who did not
            self.add(
                "start-report",
                6,
                false,
                15.0,
                Deliver::StartReport,
                START_REPORT_AFTER,
                None,
            );
            let field = self.field();
            let pole = field
                .iter()
                .find(|d| d.grid == 1)
                .map(|d| d.name.clone())
                .or_else(|| field.first().map(|d| d.name.clone()))
                .unwrap_or_default();
            let mut grid = if self.player_class_multi && self.player_grid_rank > 0 {
                self.player_grid_rank
            } else {
                field
                    .iter()
                    .find(|d| d.is_player)
                    .map(|d| d.grid)
                    .unwrap_or(0)
            };
            // LMU gives no grid slots: Grid 0 made Ed say "started from P0". Then the place at the start, else nothing.
            if grid <= 0 {
                grid = t.position;
            }

            self.add(
                "start",
                9,
                false,
                8.0,
                Deliver::Start { pole, grid },
                0.0,
                None,
            );
        }
        if t.race_state == RaceState::Racing {
            self.race_running = true;
        }
        self.last_race_state = t.race_state;
    }

    pub(super) fn say_start(&mut self, pole: &str, grid: i32) -> bool {
        if pole.is_empty() || (grid <= 0 && pole != self.player) {
            let text = self.line("race_start_plain", &[]);
            let ed = self.ed(0.6, "race_start_plain_ed", vec![]);
            return self.fred("race_start", text, ed);
        }
        // "Keep an eye on de Jong from P13" only when he starts at the front; otherwise the start is the field's
        let ed = if pole == self.player {
            self.ed(0.8, "race_start_pole_ed", vec![self.me()])
        } else if (1..=3).contains(&grid) {
            self.ed(0.8, "race_start_ed", vec![self.me(), self.player_pos(grid)])
        } else {
            self.ed(0.6, "race_start_plain_ed", vec![])
        };
        let text = self.line("race_start", &[who(pole)]);
        self.fred("race_start", text, ed)
    }

    /// Another leader without a pass: the leader went into the pits, or came to a stop. That is news, and the second
    /// sentence says why.
    pub(super) fn watch_leader(&mut self) {
        if !self.race_running || self.race_over || !self.has_field() || !self.has_race_leader() {
            return;
        }
        let leader = self
            .field()
            .first()
            .map(|d| d.name.clone())
            .unwrap_or_default();
        if leader.is_empty() || leader == self.leader {
            return;
        }
        let previous = std::mem::replace(&mut self.leader, leader.clone());
        if previous.is_empty() {
            return;
        }
        if self
            .tracker
            .as_ref()
            .is_some_and(|t| t.same_vehicle(&previous, &leader))
        {
            if self.lead_explained == previous {
                self.lead_explained = leader;
            }
            return; // a driver swap in the leading car is not a change of the race leader
        }

        // The pass or the retirement is reported a few moments later: wait a little.
        self.add(
            "new-leader",
            7,
            false,
            20.0,
            Deliver::NewLeader { leader, previous },
            3.5,
            None,
        );
    }

    pub(super) fn say_new_leader(&mut self, leader: &str, previous: &str) -> bool {
        if self.lead_explained == leader
            || self.field().first().map(|d| d.name.as_str()) != Some(leader)
        {
            return false;
        }
        self.lead_explained = leader.to_string();
        let old = self.tracker.as_ref().and_then(|t| t.get(previous));
        let ed = if old.is_some_and(|d| d.in_pit) {
            self.ed(
                1.0,
                "lead_inherited_pit_ed",
                vec![who(leader), who(previous)],
            )
        } else {
            self.ed(0.6, "lead_inherited_ed", vec![who(leader), who(previous)])
        };
        let text = self.line("lead_inherited", &[who(leader), who(previous)]);
        self.fred("lead_inherited", text, ed)
    }

    pub(super) fn leader_lap(&mut self, lap: i32) {
        self.leader_laps = lap;
        if !self.is_race() || !self.race_running {
            return;
        }

        if lap == 1 && !self.lap_one_said {
            self.lap_one_said = true;
            // Wait a little: the field has to be over the line too.
            self.add("lap-one", 6, false, 40.0, Deliver::LapOne, 6.0, None);
        }

        if self.laps_in_event > 1 && lap == self.laps_in_event - 1 && !self.final_lap_said {
            self.final_lap_said = true;
            self.add("final-lap", 7, false, 25.0, Deliver::FinalLap, 0.0, None);
        }
    }

    /// Who has gained or lost the most places off the line, against the grid; or, without big moves, the order at
    /// the front.
    pub(super) fn start_report(&mut self) -> bool {
        let f = self.field();
        if f.len() < 3 {
            return false;
        }
        // Places against the grid: overall, so not in a multiclass race (the faster classes come by anyway)
        if self.tracker.as_ref().is_some_and(|t| t.grid_known()) && !self.multiclass() {
            let with_grid: Vec<&Driver> = f.iter().filter(|d| d.grid > 0 && !d.in_pit).collect();
            let gainer = first_max_by(with_grid.iter().copied(), |d| d.grid - d.position);
            let loser = first_max_by(with_grid.iter().copied(), |d| d.position - d.grid);
            let gained = gainer.map(|d| d.grid - d.position).unwrap_or(0);
            let lost = loser.map(|d| d.position - d.grid).unwrap_or(0);
            if gained >= 2 && gained >= lost {
                let gainer = gainer.expect("gained places");
                self.start_mover = Some((gainer.name.clone(), gained));
                let text = self.line(
                    "start_gain",
                    &[
                        who(&gainer.name),
                        Arg::Int(gained),
                        Arg::Int(gainer.position),
                    ],
                );
                return self.fred("start_gain", text, None);
            }
            if lost >= 2 {
                let loser = loser.expect("lost places");
                self.start_loser = Some((loser.name.clone(), lost));
                let text = self.line(
                    "start_loss",
                    &[who(&loser.name), Arg::Int(lost), Arg::Int(loser.position)],
                );
                return self.fred("start_loss", text, None);
            }
        }
        let front = if self.multiclass() {
            self.class_field(&self.top_class())
        } else {
            f.to_vec()
        };
        if front.len() < 3 {
            return false;
        }
        let text = self.line(
            "start_clean",
            &[
                who(&front[0].name),
                who(&front[1].name),
                who(&front[2].name),
            ],
        );
        self.fred("start_clean", text, None)
    }

    pub(super) fn lap_one_summary(&mut self) -> bool {
        let f = self.field();
        if f.len() < 3 {
            return false;
        }
        let mut text = self.line(
            "lap_one",
            &[who(&f[0].name), who(&f[1].name), who(&f[2].name)],
        );
        let mut ed: Option<EdReply> = self.ed(0.5, "lap_one_ed", vec![who(&f[0].name)]);

        // Places gained or lost against the grid: overall, so not in a multiclass race.
        if self.tracker.as_ref().is_some_and(|t| t.grid_known()) && !self.multiclass() {
            let with_grid: Vec<&Driver> = f.iter().filter(|d| d.grid > 0).collect();
            // Said at the start already, and no further since: not again
            if let Some(mover) = first_max_by(with_grid.iter().copied(), |d| d.grid - d.position) {
                let gained = mover.grid - mover.position;
                let said = self
                    .start_mover
                    .as_ref()
                    .is_some_and(|(name, places)| *name == mover.name && gained <= *places);
                if gained >= 2 && !said {
                    let more = self.line(
                        "lap_one_mover",
                        &[who(&mover.name), Arg::Int(gained), Arg::Int(mover.position)],
                    );
                    text = self.join(&[text, more]);
                }
            }

            if let Some(loser) = first_max_by(with_grid.iter().copied(), |d| d.position - d.grid) {
                let lost = loser.position - loser.grid;
                let said = self
                    .start_loser
                    .as_ref()
                    .is_some_and(|(name, places)| *name == loser.name && lost <= *places);
                if lost >= 3 && !said {
                    ed = self.ed(
                        0.9,
                        "lap_one_loser_ed",
                        vec![who(&loser.name), Arg::Int(lost), Arg::Int(loser.position)],
                    );
                }
            }
        }
        self.fred("lap_one", text, ed)
    }

    pub(super) fn final_lap(&mut self) -> bool {
        let f = self.field();
        if f.len() < 2 {
            let text = self.line("final_lap", &[]);
            let ed = self.ed(0.6, "final_lap_plain_ed", vec![]);
            return self.fred("final_lap", text, ed);
        }

        let gap = self
            .tracker
            .as_ref()
            .and_then(|t| t.gap_between(&f[0].name, &f[1].name));
        let Some(g) = gap else {
            let text = self.line("final_lap_leader", &[who(&f[0].name)]);
            return self.fred("final_lap", text, None);
        };

        let ed = if g < 1.0 {
            self.ed(
                0.9,
                "final_lap_close_ed",
                vec![who(&f[1].name), who(&f[0].name)],
            )
        } else if g < 3.0 {
            self.ed(
                0.7,
                "final_lap_ed",
                vec![who(&f[0].name), Arg::Secs(g), who(&f[1].name)],
            )
        } else {
            self.ed(
                0.6,
                "final_lap_safe_ed",
                vec![who(&f[0].name), Arg::Secs(g)],
            )
        };
        // Close, it is a fight for the win; with a few seconds it is bringing it home.
        let trigger = if g < 2.0 {
            "final_lap_lead"
        } else {
            "final_lap_clear"
        };
        let text = self.line(trigger, &[who(&f[0].name), who(&f[1].name), Arg::Secs(g)]);
        self.fred("final_lap", text, ed)
    }

    /// Games without a list of drivers: the player's last lap. Also when the game says the leader has finished (AC
    /// EVO): a lapped player's race ends at the next crossing, before their count reaches the race's laps.
    pub(super) fn watch_final_lap_without_field(&mut self, t: &TelemetryData) {
        if self.has_field()
            || self.final_lap_said
            || self.laps_in_event <= 1
            || !self.race_running
            || self.player_finished
        {
            return;
        }
        if t.current_lap < self.laps_in_event && !t.leader_finished {
            return;
        }
        self.final_lap_said = true;
        self.add(
            "final-lap",
            7,
            false,
            25.0,
            Deliver::Plain {
                say_as: "final_lap".to_string(),
                line: "final_lap".to_string(),
                args: vec![],
                corner: None,
                ed: Some((0.6, "final_lap_plain_ed".to_string(), vec![])),
            },
            0.0,
            None,
        );
    }

    pub(super) fn finished(&mut self, e: &FinishEvent) {
        // The winner of another class than the overall winner's: that is news too.
        if e.class_winner && !self.winner.is_empty() && e.class != self.winner_class {
            self.add(
                &format!("class-win:{}", e.class),
                7,
                false,
                45.0,
                Deliver::ClassWin {
                    driver: e.driver_name.clone(),
                    class: e.class.clone(),
                },
                0.0,
                None,
            );
            return;
        }
        if self.winner.is_empty() {
            self.winner = e.driver_name.clone();
            self.winner_class = e.class.clone();
            self.race_over = true;
            self.moments.retain(|m| !m.routine);

            let laps = self
                .tracker
                .as_ref()
                .and_then(|t| t.get(&e.driver_name))
                .map(|d| d.laps_completed)
                .unwrap_or(self.laps_in_event);
            self.add(
                "win",
                9,
                false,
                40.0,
                Deliver::Win { e: e.clone(), laps },
                0.0,
                None,
            );
            return;
        }

        // The podium of the race: in a multiclass race that of the winner's class.
        if self.multiclass() && e.class != self.winner_class {
            return;
        }
        self.finishers.push(e.clone());
        let this = self.finishers.len() - 1;
        let p2 = self.finishers.iter().position(|f| f.position == 2);
        let p3 = self.finishers.iter().position(|f| f.position == 3);
        if let (Some(p2), Some(p3)) = (p2, p3) {
            if this == p2 || this == p3 {
                let podium = Deliver::Podium {
                    p2: self.finishers[p2].clone(),
                    p3: self.finishers[p3].clone(),
                };
                self.add("podium", 7, false, 45.0, podium, 0.0, None);
                // The end of the story: after the podium, the fastest lap of the race, the drive of the day and
                // the last word.
                self.add("wrap", 6, false, 90.0, Deliver::Wrap, 8.0, None);
            }
        }
    }

    pub(super) fn say_win(&mut self, e: &FinishEvent, laps: i32) -> bool {
        let field = self.field();
        let second = field
            .iter()
            .find(|d| d.position == 2 && d.name != e.driver_name);
        let gap = second.and_then(|s| {
            self.tracker
                .as_ref()
                .and_then(|t| t.gap_between(&e.driver_name, &s.name))
        });
        let text = match (second, gap) {
            (Some(second), Some(g)) => self.line(
                "race_win",
                &[who(&e.driver_name), who(&second.name), Arg::Secs(g)],
            ),
            _ => self.line("race_win_plain", &[who(&e.driver_name)]),
        };

        let winner = who(&e.driver_name);
        let ed = if e.grid_position == 1 && laps > 0 && e.laps_led >= laps - 1 {
            self.ed(
                1.0,
                "race_win_dominant_ed",
                vec![winner, Arg::Int(e.laps_led), Arg::Int(laps)],
            )
        } else if e.grid_position >= 4 {
            self.ed(
                1.0,
                "race_win_comeback_ed",
                vec![winner, Arg::Int(e.grid_position)],
            )
        } else if e.laps_led > 1 {
            self.ed(0.9, "race_win_ed", vec![winner, Arg::Int(e.laps_led)])
        } else {
            self.ed(0.8, "race_win_plain_ed", vec![winner])
        };
        self.fred("race_win", text, ed)
    }

    pub(super) fn say_podium(&mut self, p2: &FinishEvent, p3: &FinishEvent) -> bool {
        let on_podium = if p2.is_player {
            Some(p2)
        } else if p3.is_player {
            Some(p3)
        } else {
            None
        };
        let ed = match on_podium {
            Some(pl) if pl.grid_position > 0 && pl.grid_position > pl.position => self.ed(
                1.0,
                "podium_player_ed",
                vec![self.me(), Arg::Int(pl.grid_position)],
            ),
            _ => self.ed(
                0.6,
                "podium_ed",
                vec![who(&p2.driver_name), who(&p3.driver_name)],
            ),
        };
        let text = self.line("podium", &[who(&p2.driver_name), who(&p3.driver_name)]);
        self.fred("podium", text, ed)
    }

    /// The race in one breath, once the podium is known: who set the fastest lap, who came furthest through the
    /// field (three places or more, single-class races: a grid place is overall), and the winner once more to close.
    pub(super) fn race_wrap(&mut self) -> bool {
        if self.winner.is_empty() {
            return false;
        }
        let multiclass = self.multiclass();
        let all = self.field();
        let field: Vec<&Driver> = all
            .iter()
            .filter(|d| !multiclass || d.class == self.winner_class)
            .collect();
        let mut parts: Vec<String> = Vec::new();
        // OrderBy(BestLap).FirstOrDefault(): the first of the quickest
        let mut quickest: Option<&Driver> = None;
        for d in field.iter().copied().filter(|d| d.best_lap > 0.0) {
            if quickest.is_none_or(|q| d.best_lap < q.best_lap) {
                quickest = Some(d);
            }
        }
        if let Some(quickest) = quickest {
            parts.push(self.line(
                "race_wrap_fastest",
                &[who(&quickest.name), Arg::Lap(quickest.best_lap)],
            ));
        }
        let mover = if multiclass {
            None
        } else {
            first_max_by(
                field.iter().copied().filter(|d| {
                    d.grid > 0
                        && d.position > 0
                        && d.grid - d.position >= 3
                        && d.name != self.winner
                }),
                |d| d.grid - d.position,
            )
        };
        if let Some(mover) = mover {
            parts.push(self.line(
                "race_wrap_mover",
                &[
                    who(&mover.name),
                    Arg::Int(mover.grid),
                    Arg::Int(mover.position),
                ],
            ));
        }
        let winner = self.winner.clone();
        parts.push(self.line("race_wrap_end", &[who(&winner)]));
        let text = self.join(&parts);
        self.fred("race_wrap", text, None)
    }

    pub(super) fn watch_player_finish(&mut self, t: &TelemetryData) {
        if self.player_finished || t.race_state != RaceState::Finished || !self.start_seen {
            return;
        }
        self.player_finished = true;
        let grid = self
            .field()
            .iter()
            .find(|d| d.is_player)
            .map(|d| d.grid)
            .unwrap_or(0);

        // Wait a little: when the player wins, the tracker reports that with the winner's line.
        self.add(
            "player-finish",
            8,
            false,
            60.0,
            Deliver::PlayerFinish { grid },
            2.0,
            None,
        );
    }

    pub(super) fn say_player_finish(&mut self, grid: i32) -> bool {
        let mut grid = grid;
        let pos = if self.player_rank > 0 {
            self.player_rank
        } else {
            self.position
        };
        if self.winner == self.player && !self.player.is_empty() {
            return false;
        }
        if !self.has_field() || self.winner.is_empty() && pos == 1 {
            return if pos == 1 {
                let text = self.line("player_finish_win", &[self.me()]);
                let ed = self.ed(0.9, "race_win_plain_ed", vec![self.me()]);
                self.fred("player_finish", text, ed)
            } else {
                let text = self.line("player_finish", &[self.me(), self.player_pos(pos)]);
                self.fred("player_finish", text, None)
            };
        }

        // On the podium Fred names the player with the podium (in a race with classes only in the winner's class).
        if (pos == 2 || pos == 3)
            && (!self.player_class_multi || self.player_class == self.winner_class)
        {
            return false;
        }
        // Class winner of another class: the class-win line covers it.
        if pos == 1 && self.player_class_multi {
            return false;
        }

        if self.player_class_multi {
            grid = self.player_grid_rank;
        }
        let ed = if grid > 0 && grid - pos >= 2 {
            self.ed(
                0.9,
                "player_finish_gained_ed",
                vec![self.me(), Arg::Int(grid - pos), Arg::Int(grid)],
            )
        } else if grid > 0 && pos - grid >= 2 {
            self.ed(
                0.9,
                "player_finish_lost_ed",
                vec![self.me(), Arg::Int(pos - grid), Arg::Int(grid)],
            )
        } else {
            self.ed(
                0.5,
                "player_finish_ed",
                vec![self.me(), self.player_pos(pos)],
            )
        };
        let text = self.line("player_finish", &[self.me(), self.player_pos(pos)]);
        self.fred("player_finish", text, ed)
    }
}

// Kept next to the lines it is used with in the other parts of the port.
pub(super) fn late(arg: Arg) -> Late {
    Late::Now(arg)
}
