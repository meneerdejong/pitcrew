//! Port of `Recording/LapNumbering.cs`.

/// The lap numbers stored for one recording. The game's lap counter can go back inside a session: a restart, or AMS2
/// setting it to 0 after a return to the garage. Two laps under one number mixed their telemetry. After such a drop
/// the stored numbers go on above the highest one so far, and the coaches keep the game's own count. Stored as
/// before: telemetry.lap is the laps completed, a lap time has the number of the lap after it
/// (lap_times = telemetry.lap + 1).
#[derive(Debug, Clone)]
pub struct LapNumbering {
    offset: i32,
    last_game_lap: i32,
    top: i32,
    restarts: u32,
}

impl Default for LapNumbering {
    fn default() -> Self {
        Self { offset: 0, last_game_lap: -1, top: -1, restarts: 0 }
    }
}

impl LapNumbering {
    pub fn new() -> Self {
        Self::default()
    }

    /// How often the game's counter went back in this recording.
    pub fn restarts(&self) -> u32 {
        self.restarts
    }

    /// A new recording: the game's numbers again.
    pub fn reset(&mut self) {
        *self = Self::default();
    }

    /// Once per frame of the recording, before anything of it is stored. True when the game's counter just went back.
    pub fn frame(&mut self, game_lap: i32) -> bool {
        let back = self.last_game_lap >= 0 && game_lap < self.last_game_lap;
        if back {
            self.offset = self.top + 1 - game_lap;
            self.restarts += 1;
        }
        self.last_game_lap = game_lap;
        self.top = self.top.max(game_lap + self.offset);
        back
    }

    /// The number stored for the game's lap count (telemetry), or for the lap just completed (lap times, corner passes).
    pub fn stored(&self, game_lap: i32) -> i32 {
        game_lap + self.offset
    }
}

#[cfg(test)]
mod tests {
    use super::LapNumbering;

    #[test]
    fn numbers_go_on_above_the_highest_after_the_counter_drops() {
        let mut n = LapNumbering::new();
        for lap in [0, 0, 1, 2, 2] {
            assert!(!n.frame(lap));
            assert_eq!(n.stored(lap), lap);
        }
        assert!(n.frame(0), "back to the garage in AMS2");
        assert_eq!(n.stored(0), 3);
        assert!(!n.frame(1));
        assert_eq!(n.stored(1), 4);
        assert!(n.frame(0));
        assert_eq!(n.stored(0), 5);
        assert_eq!(n.restarts(), 2);
        n.reset();
        assert!(!n.frame(7));
        assert_eq!((n.stored(7), n.restarts()), (7, 0));
    }
}
