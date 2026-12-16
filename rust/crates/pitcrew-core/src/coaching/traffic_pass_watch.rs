//! Port of `Coaching/TrafficPassWatch.cs`.

use std::collections::{HashMap, VecDeque};

use crate::models::{ParticipantData, PitMode, TelemetryData};

#[derive(Debug, Clone, Default)]
struct Follow {
    since: f64,
    last_at: f64,
    held: f64,
    last_gap: f32,
    /// (when, the car's speed, the player's speed)
    speeds: VecDeque<(f64, f32, f32)>,
}

/// Notices when the player gets past a car that was close in front: the moment Jack can say something good about
/// driving in traffic. In a full practice at Laguna Seca (2 October, 48 AI cars of three classes) most corners had a
/// car within a second in front, so the corner coach could not judge them and Jack fell silent; passing that traffic
/// well is driving too.
///
/// A pass: a car was within [`CLOSE_SECONDS`](Self::CLOSE_SECONDS) in front of you, and within
/// [`PASS_SECONDS`](Self::PASS_SECONDS) it is at least [`BEHIND_METERS`](Self::BEHIND_METERS) behind you while still
/// driving at speed (a car that spun or stopped is not passed, it is avoided). A car that went into the pits, or
/// pulled away again, is forgotten.
///
/// How long you were held up ([`last_held_seconds`](Self::last_held_seconds)) is the time you followed it at its
/// speed, not the time it was in range: a Hypercar catching a GT3 is in range for many seconds without waiting at all
/// ("You waited behind Au and went when it was on. Well done." - "I did not wait", twice, LMU Monza 23 October). A car
/// that slows down while you do not (it let you by) was not passed by your decision ("That pass was not my choice"):
/// its pass counts as not held.
#[derive(Debug, Clone, Default)]
pub struct TrafficPassWatch {
    follow: HashMap<String, Follow>,
    last_held_seconds: f64,
    last_yielded: bool,
}

impl TrafficPassWatch {
    pub const CLOSE_SECONDS: f32 = 1.5;
    pub const PASS_SECONDS: f64 = 45.0;
    pub const BEHIND_METERS: f32 = 25.0;
    /// Following, not catching: the gap closes slower than this (m/s, about 9 km/h).
    pub const HELD_CLOSING_MS: f32 = 2.5;
    /// The gap is measured over steps this long (s): from positions 50 ms apart a few centimetres are metres a second.
    const STEP_SECONDS: f64 = 0.5;
    /// It let you by: its speed fell to this share of what it was a few seconds before, and clearly more than yours.
    const YIELD_SHARE: f32 = 0.85;
    const YIELD_LOOK_BACK: f64 = 2.5;

    pub fn new() -> Self {
        Self::default()
    }

    /// How long you followed the car just passed at its speed (s): held up, or straight past.
    pub fn last_held_seconds(&self) -> f64 {
        self.last_held_seconds
    }

    /// The car just passed slowed down for you (for the log).
    pub fn last_yielded(&self) -> bool {
        self.last_yielded
    }

    pub fn reset(&mut self) {
        self.follow.clear();
    }

    /// One frame. Returns the car just passed (its participant), or `None`. `is_player` tells the player's own entry
    /// apart (by name or position: the game's player name need not match the car's).
    pub fn update<'a>(
        &mut self,
        t: &'a TelemetryData,
        now: f64,
        is_player: impl Fn(&ParticipantData) -> bool,
    ) -> Option<&'a ParticipantData> {
        let length = t.track_length;
        if length < 500.0 || t.participants.len() < 2 || t.pit_mode != PitMode::None {
            return None;
        }
        let reach = f32::max(30.0, t.speed * Self::CLOSE_SECONDS);
        let mut passed: Option<&'a ParticipantData> = None;
        for p in &t.participants {
            if !p.is_active || p.name.is_empty() || is_player(p) {
                continue;
            }
            if p.pit_mode != PitMode::None {
                self.follow.remove(&p.name);
                continue;
            }
            let mut d = p.current_lap_distance - t.lap_distance;
            if d > length / 2.0 {
                d -= length;
            } else if d < -length / 2.0 {
                d += length;
            }

            if d > 0.0 && d < reach {
                let known = self.follow.contains_key(&p.name);
                let f = self
                    .follow
                    .entry(p.name.clone())
                    .or_insert_with(|| Follow { since: now, last_at: now, last_gap: d, ..Default::default() });
                if known && now - f.last_at >= Self::STEP_SECONDS {
                    let step = now - f.last_at;
                    if step < 2.0 && ((f.last_gap - d) as f64 / step) < Self::HELD_CLOSING_MS as f64 {
                        f.held += step;
                    }
                    f.last_at = now;
                    f.last_gap = d;
                }
                f.speeds.push_back((now, p.speed, t.speed));
                while f.speeds.len() > 2
                    && f.speeds.front().is_some_and(|&(at, _, _)| now - at > Self::YIELD_LOOK_BACK + 1.5)
                {
                    f.speeds.pop_front();
                }
                continue;
            }
            let Some(gone) = self.follow.get(&p.name) else { continue };
            if now - gone.since > Self::PASS_SECONDS || d > reach * 2.0 {
                self.follow.remove(&p.name);
                continue;
            }
            if d < -Self::BEHIND_METERS && d > -400.0 {
                let Some(gone) = self.follow.remove(&p.name) else { continue };
                if p.speed > t.speed * 0.6 && passed.is_none() {
                    passed = Some(p);
                    self.last_yielded = Self::yielded(&gone);
                    self.last_held_seconds = if self.last_yielded { 0.0 } else { gone.held };
                }
            }
        }
        passed
    }

    /// While you were close behind, its speed dropped well below what it was a few seconds before, and yours did not
    /// (both braking for a corner is no yield).
    fn yielded(f: &Follow) -> bool {
        if f.speeds.len() < 4 {
            return false;
        }
        let Some(&last) = f.speeds.back() else { return false };
        // (as the C#'s FirstOrDefault: nothing found is the all-zero entry, which is then turned down by its time)
        let before = f
            .speeds
            .iter()
            .find(|s| last.0 - s.0 <= Self::YIELD_LOOK_BACK + 0.5 && last.0 - s.0 >= Self::YIELD_LOOK_BACK - 0.5)
            .copied()
            .unwrap_or((0.0, 0.0, 0.0));
        if before.0 == 0.0 || before.1 < 5.0 || before.2 < 5.0 {
            return false;
        }
        let (car, me) = (last.1 / before.1, last.2 / before.2);
        car < Self::YIELD_SHARE && car < me - 0.1
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::DotNetRandom;

    /// tools/practice-sim, "Traffic passes": the player and one car on a 5 km lap at 20 Hz, with the tool's own noise
    /// on the lap distances (`new Random(3)`). Returns how long the player was held and whether the car yielded.
    fn pass(plan: &[(f64, f32, f32)], start_gap: f32) -> (f64, bool) {
        let mut watch = TrafficPassWatch::new();
        let mut rng = DotNetRandom::new(3);
        let length = 5000.0f32;
        let (mut me, mut car) = (1000.0f32, 1000.0 + start_gap);
        let mut now = 0.0f64;
        for _ in 0..1300 {
            if now >= 60.0 {
                break;
            }
            let &(_, v_me, v_car) = plan.iter().rev().find(|p| p.0 <= now).expect("a plan from 0 s");
            me += v_me * 0.05;
            car += v_car * 0.05;
            let mut noise = || ((rng.next_double() - 0.5) * 0.6) as f32;
            // (the C# object initialiser evaluates the player's noise first, then the other car's)
            let my_distance = me % length + noise();
            let t = TelemetryData {
                track_length: length,
                lap_distance: my_distance,
                speed: v_me,
                player_name: "Me".into(),
                position: 2,
                participants: vec![
                    ParticipantData {
                        is_active: true,
                        name: "Me".into(),
                        race_position: 2,
                        current_lap_distance: me % length,
                        speed: v_me,
                        ..Default::default()
                    },
                    ParticipantData {
                        is_active: true,
                        name: "Other".into(),
                        race_position: 1,
                        current_lap_distance: car % length + noise(),
                        speed: v_car,
                        ..Default::default()
                    },
                ],
                ..Default::default()
            };
            if watch.update(&t, now, |p| p.name == "Me").is_some() {
                return (watch.last_held_seconds(), watch.last_yielded());
            }
            now += 0.05;
        }
        (-1.0, false)
    }

    #[test]
    fn catching_a_slower_car_is_not_being_held_up() {
        // The player at 70 m/s catches a car at 55 m/s from 100 m: in range for seconds, never held up
        let (held, yielded) = pass(&[(0.0, 70.0, 55.0)], 100.0);
        assert!((0.0..2.0).contains(&held), "held {held}");
        assert!(!yielded);
    }

    #[test]
    fn following_at_its_speed_and_then_past_is_held_up() {
        // Following at 55 m/s, 25 m behind, for 12 s; then 62 m/s past
        let (held, yielded) = pass(&[(0.0, 55.0, 55.0), (12.0, 62.0, 55.0)], 25.0);
        assert!(held > 9.0 && !yielded, "held {held}, yielded {yielded}");
    }

    #[test]
    fn a_car_that_slows_to_let_you_by_is_not_your_pass() {
        // Following for 12 s, then it slows to 35 m/s while the player keeps 55: it let the player by
        let (held, yielded) = pass(&[(0.0, 55.0, 55.0), (12.0, 55.0, 35.0)], 25.0);
        assert!(yielded && held == 0.0, "held {held}, yielded {yielded}");
    }

    fn frame(me: f32, my_speed: f32, cars: &[(&str, f32, f32, PitMode)]) -> TelemetryData {
        let mut participants = vec![ParticipantData {
            is_active: true,
            name: "Me".into(),
            current_lap_distance: me,
            speed: my_speed,
            ..Default::default()
        }];
        for &(name, d, speed, pit) in cars {
            participants.push(ParticipantData {
                is_active: true,
                name: name.into(),
                current_lap_distance: d,
                speed,
                pit_mode: pit,
                ..Default::default()
            });
        }
        TelemetryData { track_length: 4000.0, lap_distance: me, speed: my_speed, participants, ..Default::default() }
    }

    #[test]
    fn a_stopped_car_a_pitting_car_and_a_car_that_pulls_away_are_no_pass() {
        // A car that stops: 20 m ahead, then 30 m behind standing still
        let mut watch = TrafficPassWatch::new();
        assert!(watch.update(&frame(1000.0, 50.0, &[("A", 1020.0, 50.0, PitMode::None)]), 0.0, |p| p.name == "Me").is_none());
        assert!(watch.update(&frame(1050.0, 50.0, &[("A", 1020.0, 0.0, PitMode::None)]), 1.0, |p| p.name == "Me").is_none());
        // forgotten: back in front and behind again at speed is a new follow first
        assert!(watch.update(&frame(1100.0, 50.0, &[("A", 1070.0, 50.0, PitMode::None)]), 2.0, |p| p.name == "Me").is_none());

        // Into the pits while followed: forgotten
        let mut watch = TrafficPassWatch::new();
        watch.update(&frame(1000.0, 50.0, &[("A", 1020.0, 50.0, PitMode::None)]), 0.0, |p| p.name == "Me");
        watch.update(&frame(1050.0, 50.0, &[("A", 1060.0, 20.0, PitMode::DrivingIntoPits)]), 1.0, |p| p.name == "Me");
        assert!(watch.update(&frame(1100.0, 50.0, &[("A", 1070.0, 50.0, PitMode::None)]), 2.0, |p| p.name == "Me").is_none());

        // Pulled away (more than twice the reach ahead): forgotten
        let mut watch = TrafficPassWatch::new();
        watch.update(&frame(1000.0, 50.0, &[("A", 1020.0, 50.0, PitMode::None)]), 0.0, |p| p.name == "Me");
        watch.update(&frame(1050.0, 50.0, &[("A", 1250.0, 80.0, PitMode::None)]), 1.0, |p| p.name == "Me");
        assert!(watch.update(&frame(1300.0, 50.0, &[("A", 1270.0, 50.0, PitMode::None)]), 2.0, |p| p.name == "Me").is_none());

        // The plain pass: in front, then 30 m behind at speed; over the line the distance wraps
        let mut watch = TrafficPassWatch::new();
        watch.update(&frame(3990.0, 50.0, &[("A", 10.0, 45.0, PitMode::None)]), 0.0, |p| p.name == "Me");
        let t = frame(60.0, 50.0, &[("A", 30.0, 45.0, PitMode::None)]);
        let passed = watch.update(&t, 1.0, |p| p.name == "Me");
        assert_eq!(passed.map(|p| p.name.as_str()), Some("A"));
        assert_eq!((watch.last_held_seconds(), watch.last_yielded()), (0.0, false));

        // The player in the pit lane, a short track or no field: nothing is followed
        let mut watch = TrafficPassWatch::new();
        let mut pit = frame(1000.0, 50.0, &[("A", 1020.0, 50.0, PitMode::None)]);
        pit.pit_mode = PitMode::InPit;
        watch.update(&pit, 0.0, |p| p.name == "Me");
        assert!(watch.update(&frame(1060.0, 50.0, &[("A", 1030.0, 50.0, PitMode::None)]), 1.0, |p| p.name == "Me").is_none());
    }
}
