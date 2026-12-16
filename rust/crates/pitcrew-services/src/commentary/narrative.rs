//! Port of `RaceCommentary.Narrative.cs`.
//!
//! A broadcast remembers what it saw, then comes back to the outcome. Everything here is observed in this continuous
//! segment: no inferred driver intentions, tyre changes, real-world identity, darkness or unseen earlier race
//! history. Bounded state survives a long race; `start_session` (including a replay seek) starts a new segment.

use pitcrew_core::models::TelemetryData;

use super::clock::{self, Ticks, NEVER};
use super::race_commentary::{Deliver, Late, RaceCommentary};
use super::speaking::Arg;
use super::text;

/// What Fred remembers of one driver in this segment.
#[derive(Debug, Clone)]
pub(super) struct DriverStory {
    /// Which story this is: a moment that waits keeps the story it was made for, as the C# closure keeps the object.
    pub(super) id: u64,
    pub(super) rank: i32,
    pub(super) worst_rank: i32,
    pub(super) stops: i32,
    pub(super) checkpoint_lap: i32,
    pub(super) in_pit: bool,
    pub(super) seen: Ticks,
    pub(super) checkpoint: Ticks,
    pub(super) last_recovery: Ticks,
}

/// At most one recovery story this often across the field (seconds).
const RECOVERY_STORY_GAP: f64 = 90.0;
/// The stories of a long race, recovered places and stints, from this long (seconds).
const LONG_RACE_SECONDS: f64 = 45.0 * 60.0;

pub(super) const NARRATIVE_ANGLES: [&str; 8] = [
    "Follow up an earlier observed event: what has actually changed for that driver since then?",
    "Compare the class leaders' observed pit-stop counts. Different counts do not establish a net race order.",
    "Pick a midfield driver who has not just been discussed; explain their observed progress.",
    "Explain how the current measured weather could affect the racing; mark consequences as possibilities.",
    "Connect one supplied circuit background fact to the present race, only when relevant.",
    "Describe a current close contest and what is at stake in that class, without predicting its outcome.",
    "Recap the race phase and an unresolved contest, using only the supplied clock and events.",
    "Describe the latest observed stint or recovery. A pit stop does not prove new tyres or refuelling.",
];

impl RaceCommentary {
    /// A race of `LONG_RACE_SECONDS` or more: by its clock, else its laps at the field's best lap. Not known: not
    /// long.
    fn long_race(&self) -> bool {
        if let (Some(elapsed), Some(remaining)) = (self.race_elapsed, self.race_remaining) {
            return elapsed + remaining >= LONG_RACE_SECONDS;
        }
        let field = self.field();
        let mut best: Option<f32> = None;
        for d in field.iter().filter(|d| d.best_lap > 0.0) {
            best = Some(match best {
                Some(b) if b <= d.best_lap => b,
                _ => d.best_lap,
            });
        }
        let best = best.unwrap_or(0.0);
        self.laps_in_event > 0
            && best > 0.0
            && (self.laps_in_event as f32 * best) as f64 >= LONG_RACE_SECONDS
    }

    pub(super) fn reset_narrative(&mut self) {
        self.stories.clear();
        self.race_events.clear();
        self.last_narrative_tick = NEVER;
        self.last_stint_story = self.now();
        self.last_recovery_story = NEVER;
        self.race_elapsed = None;
        self.race_remaining = None;
        self.race_rain = None;
        self.race_track_temperature = None;
        self.temperature_baseline = None;
        self.race_hour = -1;
        self.closing_phase = 0;
        self.narrative_turn = 0;
        self.stint_turn = 0;
        self.story_leader.clear();
    }

    pub(super) fn race_event(&mut self, fact: String) {
        self.race_events.push_back(fact);
        while self.race_events.len() > 48 {
            self.race_events.pop_front();
        }
    }

    /// What Fred noted of the race in this segment, the oldest first (at most 48): the facts the AI gets.
    pub fn race_events(&self) -> Vec<String> {
        self.race_events.iter().cloned().collect()
    }

    fn story_index(&self, name: &str) -> Option<usize> {
        self.stories.iter().position(|(n, _)| n == name)
    }

    pub(super) fn watch_narrative(&mut self, t: &TelemetryData, now: Ticks) {
        if !self.race_running
            || self.race_over
            || clock::seconds(now - self.last_narrative_tick) < 1.0
        {
            return;
        }
        self.last_narrative_tick = now;

        // A zero clock is often an unavailable value. Never invent an hour, sunrise or a timed finish from it.
        let timed = t.session_duration.is_finite()
            && t.session_time_remaining.is_finite()
            && t.session_duration > 0.0
            && t.session_time_remaining > 0.0
            && t.session_time_remaining <= t.session_duration;
        self.race_elapsed = if timed {
            Some((t.session_duration - t.session_time_remaining) as f64)
        } else {
            None
        };
        self.race_remaining = if timed {
            Some(t.session_time_remaining as f64)
        } else {
            None
        };
        self.race_rain =
            if t.rain_density.is_finite() && t.rain_density >= 0.0 && t.rain_density <= 1.0 {
                Some(t.rain_density)
            } else {
                None
            };
        self.race_track_temperature = if t.track_temp.is_finite()
            && t.track_temp > -30.0
            && t.track_temp < 90.0
            && t.track_temp != 0.0
        {
            Some(t.track_temp)
        } else {
            None
        };

        if let Some(elapsed) = self.race_elapsed {
            let hour = (elapsed / 3600.0) as i32;
            if self.race_hour >= 0 && hour > self.race_hour {
                self.add(
                    "story-hour",
                    3,
                    true,
                    40.0,
                    Deliver::plain("endurance_hour", vec![Late::Now(Arg::Int(hour))], None),
                    0.0,
                    None,
                );
                self.race_event(format!("Race clock passed {hour} completed hours."));
            }
            self.race_hour = hour;
            let phase = if t.session_duration >= 7200.0 && t.session_time_remaining <= 900.0 {
                2
            } else if t.session_duration >= 7200.0 && t.session_time_remaining <= 3600.0 {
                1
            } else {
                0
            };
            if phase > self.closing_phase {
                let trigger = if phase == 2 {
                    "endurance_final_quarter"
                } else {
                    "endurance_final_hour"
                };
                self.add(
                    "story-closing",
                    6,
                    false,
                    30.0,
                    Deliver::plain(trigger, vec![], None),
                    0.0,
                    None,
                );
                self.race_event(
                    if phase == 2 {
                        "Race clock: at most 15 minutes remain, plus any finishing lap."
                    } else {
                        "Race clock: at most 60 minutes remain, plus any finishing lap."
                    }
                    .to_string(),
                );
            }
            self.closing_phase = phase;
        }

        if let Some(temperature) = self.race_track_temperature {
            let baseline = *self.temperature_baseline.get_or_insert(temperature);
            if (temperature - baseline).abs() >= 5.0 {
                self.race_event(format!(
                    "Measured track temperature changed from {} to {} C.",
                    text::fixed_f32(baseline, 0, 1),
                    text::fixed_f32(temperature, 0, 1)
                ));
                let trigger = if temperature < baseline {
                    "endurance_track_cooling"
                } else {
                    "endurance_track_warming"
                };
                self.temperature_baseline = Some(temperature);
                self.add(
                    "story-temperature",
                    2,
                    true,
                    30.0,
                    Deliver::plain(
                        trigger,
                        vec![Late::Now(Arg::Text(text::fixed_f32(temperature, 0, 1)))],
                        None,
                    ),
                    0.0,
                    None,
                );
            }
        }

        let field = self.field();
        if field.len() < 2 {
            return;
        }
        let leader = field[0].name.clone();
        if self.has_race_leader()
            && !self.story_leader.is_empty()
            && leader != self.story_leader
            && !self
                .tracker
                .as_ref()
                .is_some_and(|tr| tr.same_vehicle(&self.story_leader, &leader))
        {
            let fact = format!(
                "Observed overall lead changed from {} to {}.",
                self.booth_name(&self.story_leader),
                self.booth_name(&leader)
            );
            self.race_event(fact);
        }
        if self.has_race_leader() {
            self.story_leader = leader;
        }

        let multi = self.multiclass();
        for d in field.iter() {
            let rank = Self::rank(d);
            if rank <= 0 {
                continue;
            }
            let index = match self.story_index(&d.name) {
                Some(index) => index,
                None => {
                    let id = self.next_story_id;
                    self.next_story_id += 1;
                    let story = DriverStory {
                        id,
                        rank,
                        worst_rank: rank,
                        stops: d.pit_stops,
                        in_pit: d.in_pit,
                        checkpoint_lap: d.laps_completed,
                        seen: NEVER,
                        checkpoint: now,
                        last_recovery: now,
                    };
                    // Also bound memory if a server continuously cycles new drivers into one session. (A .NET
                    // dictionary gives the place of the one removed to the next one added.)
                    if self.stories.len() >= 128 {
                        let mut oldest = 0;
                        for (i, (_, s)) in self.stories.iter().enumerate() {
                            if s.seen < self.stories[oldest].1.seen {
                                oldest = i;
                            }
                        }
                        self.stories[oldest] = (d.name.clone(), story);
                        oldest
                    } else {
                        self.stories.push((d.name.clone(), story));
                        self.stories.len() - 1
                    }
                }
            };
            self.stories[index].1.seen = now;
            let was_in_pit = self.stories[index].1.in_pit;
            let place = if multi {
                format!("class P{rank} in {}", d.class)
            } else {
                format!("P{rank}")
            };
            if d.in_pit && !was_in_pit {
                let fact = format!(
                    "{} entered the pits from {place}.",
                    self.booth_name(&d.name)
                );
                self.race_event(fact);
            }
            if !d.in_pit && was_in_pit {
                let fact = format!(
                    "{} returned to the track in {place}; {} observed stops.",
                    self.booth_name(&d.name),
                    d.pit_stops
                );
                self.race_event(fact);
            }
            let (story_id, worst_rank, last_recovery) = {
                let s = &mut self.stories[index].1;
                s.in_pit = d.in_pit;
                s.stops = d.pit_stops;
                s.worst_rank = s.worst_rank.max(rank);
                (s.id, s.worst_rank, s.last_recovery)
            };
            let recovered = worst_rank - rank;
            if self.long_race()
                && !d.in_pit
                && !d.finished
                && recovered >= 3
                && clock::minutes(now - last_recovery) >= 5.0
                && clock::seconds(now - self.last_recovery_story) >= RECOVERY_STORY_GAP
                && !self
                    .moments
                    .iter()
                    .any(|m| m.key.starts_with("story-recovery:"))
            {
                self.add(
                    &format!("story-recovery:{}", d.name),
                    2,
                    true,
                    20.0,
                    Deliver::StoryRecovery {
                        name: d.name.clone(),
                        story: story_id,
                        from: worst_rank,
                        rank,
                        recovered,
                    },
                    0.0,
                    None,
                );
            }
            self.stories[index].1.rank = rank;
        }

        // New facts keep this alive after hour 2 and hour 23, without replaying a finite bank of anecdotes.
        if !self.long_race()
            || clock::minutes(now - self.last_stint_story) < 10.0
            || self.moments.iter().any(|m| m.priority >= 4)
        {
            return;
        }
        let eligible: Vec<&str> = field
            .iter()
            .filter(|d| {
                !d.in_pit
                    && !d.finished
                    && self.story_index(&d.name).is_some_and(|i| {
                        let s = &self.stories[i].1;
                        clock::minutes(now - s.checkpoint) >= 10.0
                            && d.laps_completed - s.checkpoint_lap >= 2
                    })
            })
            .map(|d| d.name.as_str())
            .collect();
        if eligible.is_empty() {
            return;
        }
        let picked = eligible[self.stint_turn as usize % eligible.len()].to_string();
        self.add(
            "story-stint",
            2,
            true,
            30.0,
            Deliver::StoryStint { picked },
            0.0,
            None,
        );
    }

    pub(super) fn say_story_recovery(
        &mut self,
        name: &str,
        story: u64,
        from: i32,
        rank: i32,
        recovered: i32,
    ) -> bool {
        let field = self.field();
        let Some(current) = field.iter().find(|c| c.name == name) else {
            return false;
        };
        if current.in_pit || Self::rank(current) != rank {
            return false;
        }
        let text = self.line(
            "endurance_recovery",
            &[
                Arg::Who(name.to_string()),
                Arg::Int(recovered),
                self.pos_of(current),
            ],
        );
        if !self.fred("endurance_recovery", text, None) {
            return false;
        }
        let fact = format!(
            "{} recovered from {}P{from} to P{rank} during this observed segment.",
            self.booth_name(name),
            if self.multiclass() { "class " } else { "" }
        );
        self.race_event(fact);
        let now = self.now();
        if let Some((_, s)) = self.stories.iter_mut().find(|(_, s)| s.id == story) {
            s.worst_rank = rank;
            s.last_recovery = now;
        }
        self.last_recovery_story = now;
        true
    }

    pub(super) fn say_story_stint(&mut self, picked: &str) -> bool {
        let field = self.field();
        let Some(current) = field.iter().find(|d| d.name == picked) else {
            return false;
        };
        if current.in_pit || current.finished {
            return false;
        }
        let Some(index) = self.story_index(picked) else {
            return false;
        };
        let laps = current.laps_completed - self.stories[index].1.checkpoint_lap;
        if laps < 2 {
            return false;
        }
        let text = self.line(
            "endurance_stint",
            &[
                Arg::Who(picked.to_string()),
                Arg::Int(laps),
                self.pos_of(current),
            ],
        );
        if !self.fred("endurance_stint", text, None) {
            return false;
        }
        let fact = format!(
            "{} completed {laps} laps since the previous observed checkpoint; now {}P{}.",
            self.booth_name(picked),
            if self.multiclass() { "class " } else { "" },
            Self::rank(current)
        );
        self.race_event(fact);
        let now = self.now();
        let s = &mut self.stories[index].1;
        s.checkpoint_lap = current.laps_completed;
        s.checkpoint = now;
        self.last_stint_story = now;
        self.stint_turn += 1;
        true
    }
}
