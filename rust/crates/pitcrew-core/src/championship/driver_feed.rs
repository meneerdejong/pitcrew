//! Port of `Championship/DriverFeed.cs`.

use super::dotnet::{is_white, utc_now_iso, DotNetRandom};
use super::json::{dto, int_enum};
use super::{Driver, RaceResult};

int_enum! {
    /// Kind of race outcome: decides both the tone of the post and the colour/icon in the round panel.
    pub enum FeedCategory { Win = 0, Podium = 1, Points = 2, Midfield = 3, Back = 4, Dnf = 5 }
}

dto! {
    /// One post in the drivers' "social feed": the story behind one race result for one driver (or the player).
    /// Purely informative, saved with the season.
    pub struct DriverFeedEntry {
        pub round_number: i32 = 0,
        pub driver_id: i32 = 0,
        pub driver_name: String = String::new(),
        pub is_player: bool = false,
        pub category: FeedCategory = FeedCategory::Win,
        pub text: String = String::new(),
        /// When it was posted, as the C# `DateTime` stands in the season file ("2026-10-22T20:00:00.123+02:00").
        /// A new post gets the time of now in UTC ("...Z"); the C# writes local time with its offset.
        pub posted_at: String = utc_now_iso(),
    }
}

/// Turns a race result into a readable post for the driver feed: several variants per category (chosen with the dice
/// that are passed in) so it is not exactly the same sentence every race. Refers to cumulative season statistics
/// (wins, podiums, DNFs) the driver keeps anyway, so no separate history is needed.
///
/// The sentences are the C# ones, word for word (Dutch: the feed was never put through the app's languages).
pub fn categorize(result: &RaceResult) -> FeedCategory {
    if result.dnf {
        return FeedCategory::Dnf;
    }
    match result.finishing_position {
        1 => FeedCategory::Win,
        i32::MIN..=3 => FeedCategory::Podium,
        4..=10 => FeedCategory::Points,
        11..=20 => FeedCategory::Midfield,
        _ => FeedCategory::Back,
    }
}

/// Post in the name of an AI driver. `driver` must already be updated (points, wins, podiums and DNFs of AFTER this
/// race).
pub fn build(driver: &Driver, result: &RaceResult, round_number: i32, track_name: Option<&str>, rng: &mut DotNetRandom) -> DriverFeedEntry {
    let category = categorize(result);
    let text = phrase(
        category,
        driver.name(),
        result.finishing_position,
        round_number,
        track_name,
        driver.race_wins(),
        driver.podiums(),
        driver.dnf_count(),
        rng,
    );

    DriverFeedEntry {
        round_number,
        driver_id: driver.id(),
        driver_name: driver.name().to_string(),
        category,
        text,
        ..Default::default()
    }
}

/// Post about the human player: another tone ("jij"), and names the effect on the AI field.
pub fn build_player_post(player_result: &RaceResult, round_number: i32, track_name: Option<&str>, rng: &mut DotNetRandom) -> DriverFeedEntry {
    let category = categorize(player_result);
    let text = player_phrase(category, player_result.finishing_position, round_number, track_name, rng);

    DriverFeedEntry { round_number, driver_id: 0, driver_name: "Jij".to_string(), is_player: true, category, text, ..Default::default() }
}

fn on_track(track: Option<&str>) -> String {
    match track {
        Some(t) if !is_white(t) => format!(" op {t}"),
        _ => String::new(),
    }
}

#[allow(clippy::too_many_arguments)]
fn phrase(
    cat: FeedCategory,
    name: &str,
    position: i32,
    round: i32,
    track: Option<&str>,
    wins: i32,
    podiums: i32,
    dnfs: i32,
    rng: &mut DotNetRandom,
) -> String {
    let t = on_track(track);
    let mut options: Vec<String> = match cat {
        FeedCategory::Win => vec![
            format!("{name} pakt de zege in ronde {round}{t}! Alweer overwinning nummer {wins} dit seizoen."),
            format!("Dominant optreden van {name} — wint in ronde {round}{t}."),
            format!("{name} laat er geen twijfel over bestaan: winnaar in ronde {round}{t}."),
        ],
        FeedCategory::Podium => vec![
            format!("{name} sprint naar het podium in ronde {round}{t} — inmiddels {podiums} podiumplaatsen dit seizoen."),
            format!("Sterke race van {name}: podium in ronde {round}{t}."),
        ],
        FeedCategory::Points => vec![
            format!("{name} scoort weer punten in ronde {round}{t} met een degelijke P{position}."),
            format!("Solide optreden: {name} sleept punten binnen in ronde {round}{t}."),
        ],
        FeedCategory::Midfield => vec![
            format!("{name} eindigt buiten de punten op P{position} in ronde {round}{t} — werk aan de winkel."),
            format!("Een wat kleurloze race voor {name}: P{position} in ronde {round}{t}."),
        ],
        FeedCategory::Back => vec![
            format!("Lastige race voor {name}, die achteraan finisht op P{position} in ronde {round}{t}."),
            format!("{name} kan dit weekend geen vuist maken en eindigt als P{position} in ronde {round}{t}."),
        ],
        FeedCategory::Dnf => vec![
            format!("Domper voor {name}: uitgevallen in ronde {round}{t}. Alweer DNF nummer {dnfs} dit seizoen."),
            format!("Race voorbij voor {name} — DNF in ronde {round}{t}."),
        ],
    };
    let pick = rng.next_max(options.len() as i32) as usize;
    options.swap_remove(pick)
}

fn player_phrase(cat: FeedCategory, position: i32, round: i32, track: Option<&str>, rng: &mut DotNetRandom) -> String {
    let t = on_track(track);
    let mut options: Vec<String> = match cat {
        FeedCategory::Win => vec![
            format!("Jij wint ronde {round}{t}! Het AI-veld gaat een tandje harder werken om je bij te houden."),
            format!("Overwinning voor jou in ronde {round}{t} — verwacht een scherper veld volgende race."),
        ],
        FeedCategory::Podium => vec![format!("Podium voor jou in ronde {round}{t} — de concurrentie scherpt de messen.")],
        FeedCategory::Points => vec![format!("Punten gescoord in ronde {round}{t}. Het veld blijft alert.")],
        FeedCategory::Midfield => {
            vec![format!("Een wat rustiger weekend voor jou, P{position} in ronde {round}{t}. Het veld zakt een fractie mee.")]
        }
        FeedCategory::Back => vec![format!("Lastige race, P{position} in ronde {round}{t} — het AI-veld laat je iets meer ruimte.")],
        FeedCategory::Dnf => vec![format!("Uitgevallen in ronde {round}{t} — het veld matigt het tempo een fractie.")],
    };
    // The dice are thrown also when there is one sentence: a replay with the same seed must stay in step
    let pick = rng.next_max(options.len() as i32) as usize;
    options.swap_remove(pick)
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::championship::json;

    #[test]
    fn categories_by_position() {
        let at = |p| categorize(&RaceResult::finished(1, p));
        assert_eq!([at(1), at(2), at(3), at(4), at(10), at(11), at(20), at(21)], [
            FeedCategory::Win,
            FeedCategory::Podium,
            FeedCategory::Podium,
            FeedCategory::Points,
            FeedCategory::Points,
            FeedCategory::Midfield,
            FeedCategory::Midfield,
            FeedCategory::Back
        ]);
        assert_eq!(at(0), FeedCategory::Podium); // as the C# switch reads a position below 1
        assert_eq!(categorize(&RaceResult { driver_id: 1, finishing_position: 1, dnf: true }), FeedCategory::Dnf);
    }

    #[test]
    fn posts_read_as_the_csharp_ones() {
        let mut d = Driver::new();
        d.set_id(5);
        d.set_name("Tobias Lindner");
        d.set_race_wins(2);
        d.set_dnf_count(3);
        // Seed 1: the first throws of three are 0, then of two: 0, 0 (0.2487, 0.1107, 0.4670 of the range)
        let mut rng = DotNetRandom::new(1);
        let win = build(&d, &RaceResult::finished(5, 1), 4, Some("Oulton Park Classic"), &mut rng);
        assert_eq!(win.text, "Tobias Lindner pakt de zege in ronde 4 op Oulton Park Classic! Alweer overwinning nummer 2 dit seizoen.");
        assert_eq!((win.round_number, win.driver_id, win.driver_name.as_str(), win.is_player, win.category), (4, 5, "Tobias Lindner", false, FeedCategory::Win));
        let dnf = build(&d, &RaceResult { driver_id: 5, finishing_position: 3, dnf: true }, 4, None, &mut rng);
        assert_eq!(dnf.text, "Domper voor Tobias Lindner: uitgevallen in ronde 4. Alweer DNF nummer 3 dit seizoen.");
        let back = build(&d, &RaceResult::finished(5, 25), 4, Some("  "), &mut rng);
        assert_eq!(back.text, "Lastige race voor Tobias Lindner, die achteraan finisht op P25 in ronde 4.");

        let player = build_player_post(&RaceResult::finished(0, 3), 1, Some("Spa"), &mut rng);
        assert_eq!(player.text, "Podium voor jou in ronde 1 op Spa — de concurrentie scherpt de messen.");
        assert_eq!((player.driver_id, player.driver_name.as_str(), player.is_player), (0, "Jij", true));
        let midfield = build_player_post(&RaceResult::finished(0, 14), 2, None, &mut rng);
        assert_eq!(midfield.text, "Een wat rustiger weekend voor jou, P14 in ronde 2. Het veld zakt een fractie mee.");
    }

    #[test]
    fn every_post_costs_one_throw() {
        let d = Driver::new();
        let mut a = DotNetRandom::new(9);
        let mut b = DotNetRandom::new(9);
        build(&d, &RaceResult::finished(0, 7), 1, None, &mut a);
        build_player_post(&RaceResult::finished(0, 7), 1, None, &mut a);
        b.next();
        b.next();
        assert_eq!(a.next(), b.next());
    }

    #[test]
    fn an_entry_reads_a_csharp_date_and_writes_it_back() {
        let text = r#"{"RoundNumber":1,"DriverId":22,"DriverName":"Toby Marsden","IsPlayer":false,"Category":0,"Text":"x","PostedAt":"2026-10-22T20:00:00.123+02:00"}"#;
        let entry: DriverFeedEntry = json::from_str(text).unwrap();
        assert_eq!((entry.category, entry.posted_at.as_str()), (FeedCategory::Win, "2026-10-22T20:00:00.123+02:00"));
        assert_eq!(json::to_string(&entry), text.replace('+', "\\u002B"));
    }
}
