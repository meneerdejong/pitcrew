//! Port of `Coaching/CircuitIdentity.cs`.

use super::track_guides::TrackGuides;

/// The same circuit in different games: every game names its tracks its own way (Monza is "Monza" in AMS2, "Autodromo
/// Nazionale Monza" in LMU, "monza" in AC and "Autodromo di Monza" in RaceRoom), so the circuit is known by the track
/// guide its name finds ([`TrackGuides::find`]), and the layout by its length: within 3% is the same layout (the GP
/// layouts of Monza run from 5755 to 5789 m across the games, Imola 4897 to 4909 m), a club or junior layout is far
/// off.
pub struct CircuitIdentity;

impl CircuitIdentity {
    pub const LENGTH_TOLERANCE: f32 = 0.03;

    /// The key of the circuit for this name and layout, or `None` when PitCrew does not know it.
    pub fn key(track: &str, variation: &str) -> Option<&'static str> {
        TrackGuides::find(track, variation)
    }

    pub fn same_layout(length_a: f32, length_b: f32) -> bool {
        length_a >= 500.0
            && length_b >= 500.0
            && (length_a - length_b).abs() <= Self::LENGTH_TOLERANCE * length_a.max(length_b)
    }

    pub fn same_circuit(
        track_a: &str,
        variation_a: &str,
        length_a: f32,
        track_b: &str,
        variation_b: &str,
        length_b: f32,
    ) -> bool {
        if !Self::same_layout(length_a, length_b) {
            return false;
        }
        let a = Self::key(track_a, variation_a);
        a.is_some() && a == Self::key(track_b, variation_b)
    }

    /// A game's name as the coaches say it: "RaceRoom" for "RaceRoom Racing Experience", else the name.
    pub fn spoken_game(game: &str) -> String {
        if game.trim().is_empty() {
            String::new()
        } else if game.get(..8).is_some_and(|start| start.eq_ignore_ascii_case("RaceRoom")) {
            "RaceRoom".to_string()
        } else {
            game.trim().to_string()
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_same_circuit_in_two_games_is_known_by_its_guide_and_its_length() {
        assert!(CircuitIdentity::same_circuit("Monza", "Monza_2005", 5789.0, "Autodromo Nazionale Monza", "", 5755.0));
        assert!(CircuitIdentity::same_circuit("monza", "", 5758.0, "Autodromo di Monza", "Grand Prix", 5770.0));
        // A junior layout is far off in length; another circuit of the same length is another guide
        assert!(!CircuitIdentity::same_circuit("Monza", "", 5789.0, "Monza", "Junior", 2405.0));
        assert!(!CircuitIdentity::same_circuit("Monza", "", 5789.0, "Imola", "", 5789.0));
        // A circuit PitCrew does not know is never the same as anything, itself included
        assert!(!CircuitIdentity::same_circuit("Tsukuba", "", 2045.0, "Tsukuba", "", 2045.0));
        assert_eq!(CircuitIdentity::key("Circuit de Spa-Francorchamps", ""), Some("spa"));
        assert_eq!(CircuitIdentity::key("Tsukuba", ""), None);
    }

    #[test]
    fn a_layout_is_the_same_within_three_percent() {
        assert!(CircuitIdentity::same_layout(4897.0, 4909.0));
        assert!(CircuitIdentity::same_layout(1000.0, 970.0));
        assert!(!CircuitIdentity::same_layout(1000.0, 969.0));
        assert!(!CircuitIdentity::same_layout(400.0, 400.0));
        assert!(!CircuitIdentity::same_layout(f32::NAN, 4000.0));
    }

    #[test]
    fn a_game_is_said_by_its_short_name() {
        assert_eq!(CircuitIdentity::spoken_game("RaceRoom Racing Experience"), "RaceRoom");
        assert_eq!(CircuitIdentity::spoken_game("raceroom"), "RaceRoom");
        assert_eq!(CircuitIdentity::spoken_game(" Le Mans Ultimate "), "Le Mans Ultimate");
        assert_eq!(CircuitIdentity::spoken_game("  "), "");
    }
}
