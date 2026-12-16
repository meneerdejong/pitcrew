//! Port of `Recording/LiveFrameFilter.cs`.

use crate::models::{GameState, TelemetryData};
use std::collections::VecDeque;

type Signature = (f32, f32, f32, f32, f32, f32, f32, f32);

#[derive(Debug, Clone, Copy)]
struct Seen {
    at: f64,
    x: f32,
    y: f32,
    z: f32,
    speed: f32,
}

/// Which of the game's frames are the player's own driving, and so may be recorded, finish a lap or feed the corner
/// data: not the pause screen, menus, restarts, replays, another car on screen, or the same frozen frame over and
/// over while the game loads. What all drivers send is what the coaches learn from, so only live driving counts.
#[derive(Debug, Clone, Default)]
pub struct LiveFrameFilter {
    live: bool,
    fresh: bool,
    teleport: bool,
    not_player: bool,
    last_sequence: u32,
    last_signature: Option<Signature>,
    recent: VecDeque<Seen>,
}

impl LiveFrameFilter {
    pub fn new() -> Self {
        Self::default()
    }

    /// The player drives: the game runs the session with the player's own car on screen.
    pub fn live(&self) -> bool {
        self.live
    }
    /// A new frame of the game, not the previous one again (a paused or frozen feed repeats itself).
    pub fn fresh(&self) -> bool {
        self.fresh
    }
    /// The car got further in the last second than its speed allows: a reset, a jump in the feed, a camera fly-by.
    pub fn teleport(&self) -> bool {
        self.teleport
    }
    /// A replay or another car on screen: nothing in the frame is the player's driving.
    pub fn not_player(&self) -> bool {
        self.not_player
    }
    /// Live, new and continuous: a frame to record.
    pub fn recordable(&self) -> bool {
        self.live && self.fresh && !self.teleport
    }

    /// `now` in seconds on a clock that only runs forward; `replay_viewing`: the user said this feed is a replay.
    pub fn classify(&mut self, t: &TelemetryData, now: f64, replay_viewing: bool) {
        self.not_player = replay_viewing
            || t.replay.as_ref().and_then(|r| r.active) == Some(true)
            || matches!(t.game_state, GameState::IngameReplay | GameState::FrontEndReplay)
            || t.viewing_other_car;
        self.live = t.game_state == GameState::IngamePlaying && !self.not_player;

        // The sequence number where the game has one (AMS2, AC, LMU), and the frame itself: BeamNG keeps counting
        // while paused.
        let [px, py, pz] = t.world_position;
        let signature: Signature = (px, py, pz, t.speed, t.rpm, t.throttle, t.brake, t.current_lap_time);
        let new_sequence = t.sequence_number == 0 || t.sequence_number != self.last_sequence;
        self.fresh = new_sequence && Some(signature) != self.last_signature;
        self.last_sequence = t.sequence_number;
        self.last_signature = Some(signature);

        // Where the car was about a second ago against how fast it went since. Frame to frame the app's clock jitters
        // too much (25 m in 0.07 s at 84 m/s is a late tick, not a jump); over a second a car cannot cover twice its
        // speed.
        self.teleport = false;
        if self.live && self.fresh {
            while self.recent.front().is_some_and(|f| now - f.at > 1.5) {
                self.recent.pop_front();
            }
            let mut then = None;
            let mut fastest = t.speed;
            for f in &self.recent {
                fastest = fastest.max(f.speed);
                if now - f.at >= 0.8 {
                    then = Some(*f);
                }
            }
            if let Some(a) = then {
                let (dx, dy, dz) = (px - a.x, py - a.y, pz - a.z);
                let elapsed = (now - a.at) as f32;
                self.teleport = (dx * dx + dy * dy + dz * dz).sqrt() > fastest * elapsed * 2.0 + 30.0;
            }
            self.recent.push_back(Seen { at: now, x: px, y: py, z: pz, speed: t.speed });
        } else if !self.live {
            // After a pause, a menu or a replay the car may have been put elsewhere (the pits, a restart).
            self.recent.clear();
        }
    }

    /// Why the frame is not recorded, in a few words; "live" if it is.
    pub fn reason(&self, t: &TelemetryData) -> String {
        if self.not_player {
            if t.viewing_other_car { "another car on screen" } else { "replay" }.to_string()
        } else if !self.live {
            format!("{:?}", t.game_state)
        } else if !self.fresh {
            "repeated frame".to_string()
        } else if self.teleport {
            "car jumped".to_string()
        } else {
            "live".to_string()
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn at(x: f32, speed: f32, sequence: u32) -> TelemetryData {
        TelemetryData {
            game_state: GameState::IngamePlaying,
            world_position: [x, 0.0, 0.0],
            speed,
            sequence_number: sequence,
            ..Default::default()
        }
    }

    #[test]
    fn steady_driving_is_recordable_and_a_repeat_is_not() {
        let mut filter = LiveFrameFilter::new();
        let mut x = 0.0;
        for i in 0..100u32 {
            filter.classify(&at(x, 60.0, i + 1), i as f64 * 0.02, false);
            assert!(filter.recordable(), "frame {i}: {}", filter.reason(&at(x, 60.0, i + 1)));
            x += 60.0 * 0.02;
        }
        let frozen = at(x, 60.0, 100);
        filter.classify(&frozen, 2.0, false);
        assert!(!filter.fresh() && !filter.recordable());
        assert_eq!(filter.reason(&frozen), "repeated frame");
    }

    #[test]
    fn a_jump_is_caught_within_a_second_or_so() {
        let mut filter = LiveFrameFilter::new();
        let mut x = 0.0;
        let mut seq = 0;
        let mut now = 0.0;
        for _ in 0..100 {
            seq += 1;
            filter.classify(&at(x, 60.0, seq), now, false);
            x += 1.2;
            now += 0.02;
        }
        filter.classify(&at(x + 2000.0, 60.0, seq + 1), now, false);
        assert!(filter.teleport() && !filter.recordable());
        assert_eq!(filter.reason(&at(x, 60.0, 0)), "car jumped");
    }

    #[test]
    fn a_replay_a_menu_and_another_car_are_not_the_player() {
        let mut filter = LiveFrameFilter::new();
        let replay = TelemetryData { game_state: GameState::IngameReplay, ..at(0.0, 50.0, 1) };
        filter.classify(&replay, 0.0, false);
        assert!(filter.not_player() && !filter.live());
        assert_eq!(filter.reason(&replay), "replay");

        let other = TelemetryData { viewing_other_car: true, ..at(1.0, 50.0, 2) };
        filter.classify(&other, 0.1, false);
        assert_eq!(filter.reason(&other), "another car on screen");

        let paused = TelemetryData { game_state: GameState::IngamePaused, ..at(2.0, 0.0, 3) };
        filter.classify(&paused, 0.2, false);
        assert_eq!(filter.reason(&paused), "IngamePaused");

        filter.classify(&at(3.0, 50.0, 4), 0.3, true);
        assert!(filter.not_player(), "the user said this feed is a replay");
    }
}
