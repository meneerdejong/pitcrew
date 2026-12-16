//! Port of `Championship/PlayerProfile.cs`.

use super::dotnet::{clamp_f32, custom_fixed_f32};
use super::json::{null_default, SkipNull};
use super::RaceResult;
use serde::ser::SerializeStruct;

/// The profile of the human player, on the same 0-1 scale as the AI skills so you can put your own level right next
/// to the AI's.
///
/// Deliberately one main figure ([`rating`](Self::rating), to compare with race_skill) plus real, counted statistics.
/// No "tyre management" or "wet weather" is made up for the player: from a finishing position only pace can be
/// derived, and a made-up number would look just as real as a measured one.
#[derive(Debug, Clone, PartialEq, serde::Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct PlayerProfile {
    #[serde(deserialize_with = "null_default")]
    pub name: String,
    /// Estimated level on the AI scale (0.0001-0.9999). Only means something once `rated_races` > 0.
    pub rating: f32,
    /// Number of races that really contributed to the rating (DNFs do not count: retiring says nothing about pace).
    pub rated_races: i32,
    pub races: i32,
    pub wins: i32,
    pub podiums: i32,
    pub dnf_count: i32,
    pub championship_points: i32,
    /// Races in a row in which the player beat nobody (a DNF leaves it as it is).
    pub last_place_streak: i32,
    /// All finishing positions in order (0 = DNF), for average and form.
    #[serde(deserialize_with = "null_default")]
    pub finish_history: Vec<i32>,
}

impl Default for PlayerProfile {
    fn default() -> Self {
        Self {
            name: "Speler".to_string(),
            rating: 0.0,
            rated_races: 0,
            races: 0,
            wins: 0,
            podiums: 0,
            dnf_count: 0,
            championship_points: 0,
            last_place_streak: 0,
            finish_history: Vec::new(),
        }
    }
}

impl SkipNull for PlayerProfile {}

// By hand: System.Text.Json also writes the read-only HasRating, after the others.
impl serde::Serialize for PlayerProfile {
    fn serialize<S: serde::Serializer>(&self, serializer: S) -> Result<S::Ok, S::Error> {
        let mut s = serializer.serialize_struct("PlayerProfile", 11)?;
        s.serialize_field("Name", &self.name)?;
        s.serialize_field("Rating", &self.rating)?;
        s.serialize_field("RatedRaces", &self.rated_races)?;
        s.serialize_field("Races", &self.races)?;
        s.serialize_field("Wins", &self.wins)?;
        s.serialize_field("Podiums", &self.podiums)?;
        s.serialize_field("DnfCount", &self.dnf_count)?;
        s.serialize_field("ChampionshipPoints", &self.championship_points)?;
        s.serialize_field("LastPlaceStreak", &self.last_place_streak)?;
        s.serialize_field("FinishHistory", &self.finish_history)?;
        s.serialize_field("HasRating", &self.has_rating())?;
        s.end()
    }
}

impl PlayerProfile {
    pub fn has_rating(&self) -> bool {
        self.rated_races > 0
    }

    /// Readable summary for the profile panel (the number with a decimal point, whatever the language of Windows; the
    /// C# shows a comma there on a Dutch system).
    pub fn describe(&self) -> String {
        if self.has_rating() {
            format!(
                "Niveau {} — {} race(s), {} zege(s), {} podium(s), {} DNF(s)",
                custom_fixed_f32(self.rating, 4),
                self.races,
                self.wins,
                self.podiums,
                self.dnf_count
            )
        } else {
            "Nog geen niveau bepaald — rijd een race om beoordeeld te worden".to_string()
        }
    }
}

/// Works out the level of the player from one race result: not from the position as such, but from WHERE the player
/// landed in the skill spread of the field he drove against. Beat a field of 0.05s and you are ~0.05; beat everyone
/// and you are demonstrably above it, and the estimate moves further up every race until the AI catches up.
pub mod player_rating {
    use super::*;

    /// How far above/below the field the estimate goes when the player beats everyone or is last: without this the
    /// estimate could never leave the range of the current field.
    pub const EXTRAPOLATION_MARGIN: f32 = 0.05;

    /// The win-streak and last-place-streak factor on [`EXTRAPOLATION_MARGIN`] stops here.
    pub const MAX_STREAK_FACTOR: i32 = 3;

    pub const MIN_RATING: f32 = 0.0001;
    pub const MAX_RATING: f32 = 0.9999;

    /// The level one race implies: the `beaten`/`field_count` quantile of the skills of the field driven against.
    ///
    /// `last_streak`: races in a row with nobody beaten, this one included: the mirror of the win streak.
    pub fn implied_skill(field_skills: &[f32], beaten: i32, field_count: i32, win_streak: i32, last_streak: i32) -> f32 {
        if field_skills.is_empty() || field_count <= 0 {
            return 0.5;
        }

        let mut sorted = field_skills.to_vec();
        sorted.sort_by(f32::total_cmp);
        let fraction = clamp_f32(beaten as f32 / field_count as f32, 0.0, 1.0);

        // Each win in a row puts the estimate further above the field: winning a whole season of rental karts by a
        // mile while the AI crept up a little per race was the 8 October career test.
        if fraction >= 1.0 {
            return clamp_f32(
                sorted[sorted.len() - 1] + EXTRAPOLATION_MARGIN * (1 + (win_streak - 1).max(0)).min(MAX_STREAK_FACTOR) as f32,
                MIN_RATING,
                MAX_RATING,
            );
        }
        // And each last place in a row puts it further below: a slider set far too high kept the player last for a
        // whole season while the estimate came down one margin per race (tools/champ-sim, 22 October 2026)
        if fraction <= 0.0 {
            return clamp_f32(
                sorted[0] - EXTRAPOLATION_MARGIN * (1 + (last_streak - 1).max(0)).min(MAX_STREAK_FACTOR) as f32,
                MIN_RATING,
                MAX_RATING,
            );
        }

        let position = fraction * (sorted.len() - 1) as f32;
        let low = (position as f64).floor() as usize;
        let high = (low + 1).min(sorted.len() - 1);
        let t = position - low as f32;

        clamp_f32(sorted[low] + (sorted[high] - sorted[low]) * t, MIN_RATING, MAX_RATING)
    }

    /// Mixes the new estimate into the existing rating. The first rated race counts in full (there is no history
    /// yet), after that every race weighs less, with a floor so the rating always keeps reacting to a change of form.
    pub fn blend(current_rating: f32, implied_skill: f32, rated_races_so_far: i32) -> f32 {
        // At least half of the new estimate every race (it was a quarter): the field must follow a player who
        // improves within a season, not over two.
        let k = if rated_races_so_far <= 0 { 1.0 } else { (1.0f32 / (rated_races_so_far as f32 + 1.0)).max(0.5) };
        clamp_f32(current_rating + k * (implied_skill - current_rating), MIN_RATING, MAX_RATING)
    }

    /// How many AI drivers the player stayed ahead of (an AI that retired counts as beaten as long as the player
    /// himself finished).
    pub fn count_beaten(ai_results: &[RaceResult], player_result: &RaceResult) -> i32 {
        if player_result.dnf {
            return 0;
        }
        ai_results.iter().filter(|r| r.dnf || r.finishing_position > player_result.finishing_position).count() as i32
    }
}

#[cfg(test)]
mod tests {
    use super::player_rating::*;
    use super::*;
    use crate::championship::json;

    // Expected values: the C# with the same input (.NET 10)
    #[test]
    fn implied_skill_is_the_quantile_of_the_field() {
        let field = [0.60f32, 0.65, 0.70, 0.52, 0.81];
        let implied: Vec<f32> = (0..=5).map(|b| implied_skill(&field, b, 5, 2, 2)).collect();
        assert_eq!(implied, [0.42, 0.584, 0.63, 0.66999996, 0.722, 0.91]);
        assert_eq!(implied_skill(&[], 1, 3, 0, 0), 0.5);
        assert_eq!(implied_skill(&field, 1, 0, 0, 0), 0.5);
    }

    // tools/champ-sim: "last place: one margin below the field, a margin more for every last place in a row, up to
    // the same cap as wins"
    #[test]
    fn last_place_streak_goes_a_margin_further_each_race() {
        let field = [0.60f32, 0.65, 0.70];
        assert!((implied_skill(&field, 0, 3, 0, 1) - (0.60 - EXTRAPOLATION_MARGIN)).abs() < 1e-5);
        assert!((implied_skill(&field, 0, 3, 0, 3) - (0.60 - 3.0 * EXTRAPOLATION_MARGIN)).abs() < 1e-5);
        assert!((implied_skill(&field, 0, 3, 0, 9) - (0.60 - MAX_STREAK_FACTOR as f32 * EXTRAPOLATION_MARGIN)).abs() < 1e-5);
        assert!((implied_skill(&field, 3, 3, 9, 0) - (0.70 + 3.0 * EXTRAPOLATION_MARGIN)).abs() < 1e-5);
        assert_eq!(implied_skill(&[0.99], 1, 1, 3, 0), MAX_RATING);
        assert_eq!(implied_skill(&[0.01], 0, 1, 0, 3), MIN_RATING);
    }

    #[test]
    fn blend_counts_the_first_race_in_full_then_half() {
        assert_eq!([blend(0.4, 0.7, 0), blend(0.4, 0.7, 1), blend(0.4, 0.7, 5)], [0.7, 0.55, 0.55]);
    }

    #[test]
    fn beaten_counts_retired_ai_unless_the_player_retired() {
        let ai = [RaceResult::finished(1, 1), RaceResult::finished(2, 3), RaceResult { driver_id: 3, finishing_position: 4, dnf: true }];
        assert_eq!(count_beaten(&ai, &RaceResult::finished(0, 2)), 2);
        assert_eq!(count_beaten(&ai, &RaceResult { driver_id: 0, finishing_position: 2, dnf: true }), 0);
    }

    #[test]
    fn describes_and_serialises_as_the_csharp() {
        let p = PlayerProfile { rating: 0.42345, rated_races: 2, races: 3, wins: 1, podiums: 2, dnf_count: 1, ..Default::default() };
        assert_eq!(p.describe(), "Niveau 0.4235 — 3 race(s), 1 zege(s), 2 podium(s), 1 DNF(s)");
        assert_eq!(PlayerProfile::default().describe(), "Nog geen niveau bepaald — rijd een race om beoordeeld te worden");
        assert_eq!(
            json::to_string(&PlayerProfile::default()),
            r#"{"Name":"Speler","Rating":0,"RatedRaces":0,"Races":0,"Wins":0,"Podiums":0,"DnfCount":0,"ChampionshipPoints":0,"LastPlaceStreak":0,"FinishHistory":[],"HasRating":false}"#
        );
        let back: PlayerProfile = json::from_str(&json::to_string(&p)).unwrap();
        assert_eq!(back, p);
    }
}
