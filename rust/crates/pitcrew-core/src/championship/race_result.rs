//! Port of `Championship/RaceResult.cs`.

/// Result of one driver in one race, input for
/// [`ChampionshipEngine::process_race_results`](super::ChampionshipEngine::process_race_results).
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct RaceResult {
    pub driver_id: i32,
    /// 1 up to the number of entrants. Ignored when `dnf` is true.
    pub finishing_position: i32,
    pub dnf: bool,
}

impl RaceResult {
    pub fn finished(driver_id: i32, finishing_position: i32) -> Self {
        Self { driver_id, finishing_position, dnf: false }
    }
}

/// One car of a finished race as the game classified it: the C# passes these around as a
/// `(string Name, int Position, bool Dnf)` tuple (the engine's result matching, the retired-race watch).
#[derive(Debug, Clone, PartialEq, Eq, Default)]
pub struct ClassifiedCar {
    pub name: String,
    pub position: i32,
    pub dnf: bool,
}

impl ClassifiedCar {
    pub fn new(name: &str, position: i32, dnf: bool) -> Self {
        Self { name: name.to_string(), position, dnf }
    }
}
