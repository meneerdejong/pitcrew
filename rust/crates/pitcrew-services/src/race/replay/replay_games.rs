//! Port of `Replay/ReplayGames.cs`.

use pitcrew_core::championship::dotnet::to_lower_invariant;

/// Names used by readers and settings. Evidence on each frame determines what a coach can actually describe.
pub struct ReplayGames;

impl ReplayGames {
    pub fn code(game: &str) -> &'static str {
        match to_lower_invariant(game.trim()).as_str() {
            "ams2" | "automobilista 2" => "AMS2",
            "ac" | "assetto corsa" => "AC",
            "acc" | "assetto corsa competizione" => "ACC",
            "ace" | "acevo" | "assetto corsa evo" => "ACE",
            "acr" | "assetto corsa rally" => "ACR",
            "rbr" | "richard burns rally" => "RBR",
            "lmu" | "le mans ultimate" => "LMU",
            "rr" | "r3e" | "raceroom" | "raceroom racing experience" => "RR",
            "bng" | "beamng" | "beamng.drive" => "BNG",
            _ => "",
        }
    }
}
