//! Port of `Coaching/CommunityInsights.cs`.

use std::collections::HashMap;

use super::track_corner_map::{TrackCornerMap, TrackTurn};

/// One driver's figures for one corner (the server numbers the drivers, it does not name them).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct InsightDriver {
    pub driver: i32,
    pub time_left: Option<f32>,
    pub brake_spread: Option<f32>,
}

/// A corner of one source (a game's name for the track) as the server sends it.
#[derive(Debug, Clone, PartialEq)]
pub struct InsightCorner {
    pub turn: i32,
    pub name: Option<String>,
    pub drivers: Vec<InsightDriver>,
}

/// One source: `same_track` when it is this session's own game, track and layout.
#[derive(Debug, Clone, PartialEq)]
pub struct InsightSource {
    pub same_track: bool,
    pub corners: Vec<InsightCorner>,
}

/// A corner as the other PitCrew drivers drive it: how many drivers, the typical time between their usual pass and
/// their best (the median over the drivers) and how far their brake point moves.
#[derive(Debug, Clone, PartialEq)]
pub struct CommunityCorner {
    pub turn: i32,
    pub name: Option<String>,
    pub drivers: i32,
    pub time_left: f32,
    pub brake_spread: f32,
}

/// What the other PitCrew drivers find hard on this circuit (the owner, 28 October 2026: "the coaches should also be
/// able to gather information from other PitCrew users who already driven the track"). The sources are the track's
/// names in every game on the same circuit (`CircuitIdentity`); a corner with a name (Curva Grande) is the same corner
/// in every game, one without a name only counts from this game's own track, where the numbers are the same.
pub struct CommunityInsights;

struct Entry {
    turn: i32,
    name: Option<String>,
    /// Per driver, in the order first seen: what is left, and the brake spread.
    drivers: Vec<(i32, Vec<f32>, Vec<f32>)>,
}

impl CommunityInsights {
    /// Fewer drivers than this is one driver's habit, not something the track does.
    pub const MIN_DRIVERS: usize = 2;

    pub fn merge(sources: &[InsightSource]) -> Vec<CommunityCorner> {
        let mut by_corner: Vec<Entry> = Vec::new();
        let mut index: HashMap<String, usize> = HashMap::new();
        for source in sources {
            for corner in &source.corners {
                let name = corner.name.as_deref().map(str::trim).filter(|n| !n.is_empty()).map(str::to_string);
                if name.is_none() && !source.same_track {
                    continue;
                }
                let key = match &name {
                    Some(n) => format!("n:{}", n.to_lowercase()),
                    None => format!("t:{}", corner.turn),
                };
                let at = *index.entry(key).or_insert_with(|| {
                    by_corner.push(Entry { turn: corner.turn, name: name.clone(), drivers: Vec::new() });
                    by_corner.len() - 1
                });
                let entry = &mut by_corner[at];
                for d in &corner.drivers {
                    let lists = match entry.drivers.iter().position(|x| x.0 == d.driver) {
                        Some(i) => &mut entry.drivers[i],
                        None => {
                            entry.drivers.push((d.driver, Vec::new(), Vec::new()));
                            entry.drivers.last_mut().unwrap()
                        }
                    };
                    if let Some(t) = d.time_left.filter(|t| t.is_finite()) {
                        lists.1.push(t);
                    }
                    if let Some(b) = d.brake_spread.filter(|b| b.is_finite()) {
                        lists.2.push(b);
                    }
                }
            }
        }

        let mut result = Vec::new();
        for entry in by_corner {
            if entry.drivers.len() < Self::MIN_DRIVERS {
                continue;
            }
            let left: Vec<f32> = entry.drivers.iter().filter(|v| !v.1.is_empty()).map(|v| median(&v.1)).collect();
            let brake: Vec<f32> = entry.drivers.iter().filter(|v| !v.2.is_empty()).map(|v| median(&v.2)).collect();
            result.push(CommunityCorner {
                turn: entry.turn,
                name: entry.name,
                drivers: entry.drivers.len() as i32,
                time_left: if left.len() >= Self::MIN_DRIVERS { median(&left) } else { f32::NAN },
                brake_spread: if brake.len() >= Self::MIN_DRIVERS { median(&brake) } else { f32::NAN },
            });
        }
        result.sort_by_key(|c| c.turn);
        result
    }

    /// This corner on the player's map: by its name, else (same track) by the circuit's number.
    pub fn on_map<'a>(corner: &CommunityCorner, map: &'a TrackCornerMap) -> Option<&'a TrackTurn> {
        match &corner.name {
            Some(name) => map
                .turns
                .iter()
                .find(|t| t.name.as_deref().is_some_and(|n| n.trim().to_uppercase() == name.to_uppercase())),
            None => map.turns.iter().find(|t| t.label() == corner.turn && t.name.as_deref().unwrap_or("").is_empty()),
        }
    }
}

fn median(values: &[f32]) -> f32 {
    let mut sorted = values.to_vec();
    sorted.sort_by(|a, b| a.partial_cmp(b).unwrap_or(std::cmp::Ordering::Equal));
    let mid = sorted.len() / 2;
    if sorted.len() % 2 == 1 {
        sorted[mid]
    } else {
        (sorted[mid - 1] + sorted[mid]) / 2.0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn driver(driver: i32, time_left: f32, brake_spread: f32) -> InsightDriver {
        InsightDriver {
            driver,
            time_left: Some(time_left).filter(|v| !v.is_nan()),
            brake_spread: Some(brake_spread).filter(|v| !v.is_nan()),
        }
    }

    fn corner(turn: i32, name: Option<&str>, drivers: Vec<InsightDriver>) -> InsightCorner {
        InsightCorner { turn, name: name.map(str::to_string), drivers }
    }

    #[test]
    fn a_named_corner_is_the_same_corner_in_every_game_a_numbered_one_only_on_this_track() {
        let own = InsightSource {
            same_track: true,
            corners: vec![
                corner(4, Some("Curva Grande"), vec![driver(1, 0.30, 6.0), driver(2, 0.50, 10.0)]),
                corner(2, None, vec![driver(1, 0.20, f32::NAN), driver(2, 0.10, 4.0), driver(3, 0.40, 8.0)]),
                corner(9, None, vec![driver(1, 0.90, 3.0)]),
            ],
        };
        let other_game = InsightSource {
            same_track: false,
            corners: vec![
                // The same corner under another number, with driver 2 again and a third driver
                corner(3, Some(" curva grande "), vec![driver(2, 0.70, 12.0), driver(5, 0.20, f32::NAN)]),
                // Without a name the number means nothing in another game
                corner(2, Some("  "), vec![driver(7, 9.0, 9.0), driver(8, 9.0, 9.0)]),
            ],
        };
        let merged = CommunityInsights::merge(&[own, other_game]);
        assert_eq!(merged.len(), 2, "one driver alone at turn 9 is his habit");
        // Ordered by turn number
        assert_eq!((merged[0].turn, merged[0].name.as_deref(), merged[0].drivers), (2, None, 3));
        assert!((merged[0].time_left - 0.20).abs() < 1e-6);
        assert!((merged[0].brake_spread - 6.0).abs() < 1e-6);
        // Curva Grande: driver 1 0.30, driver 2 the median of 0.50 and 0.70, driver 5 0.20 → the median is 0.30
        assert_eq!((merged[1].turn, merged[1].name.as_deref(), merged[1].drivers), (4, Some("Curva Grande"), 3));
        assert!((merged[1].time_left - 0.30).abs() < 1e-6, "{}", merged[1].time_left);
        assert!((merged[1].brake_spread - 8.5).abs() < 1e-6, "{}", merged[1].brake_spread);
        // A figure from one driver only is no figure
        let thin = CommunityInsights::merge(&[InsightSource {
            same_track: true,
            corners: vec![corner(1, None, vec![driver(1, 0.3, f32::NAN), driver(2, f32::NAN, f32::NAN)])],
        }]);
        assert!(thin[0].time_left.is_nan() && thin[0].brake_spread.is_nan() && thin[0].drivers == 2);
    }

    #[test]
    fn a_corner_is_found_on_the_map_by_its_name_or_the_circuits_number() {
        let mut map = TrackCornerMap { track_length: 5000.0, ..Default::default() };
        map.turns.push(TrackTurn { number: 1, name: Some("Prima Variante".into()), ..Default::default() });
        map.turns.push(TrackTurn { number: 2, official: Some(3), ..Default::default() });
        map.turns.push(TrackTurn { number: 3, name: Some("Curva Grande ".into()), ..Default::default() });
        let named = CommunityCorner { turn: 9, name: Some("curva grande".into()), drivers: 2, time_left: 0.1, brake_spread: 1.0 };
        assert_eq!(CommunityInsights::on_map(&named, &map).map(|t| t.number), Some(3));
        let numbered = CommunityCorner { turn: 3, name: None, drivers: 2, time_left: 0.1, brake_spread: 1.0 };
        assert_eq!(CommunityInsights::on_map(&numbered, &map).map(|t| t.number), Some(2), "by the number the driver hears");
        let gone = CommunityCorner { turn: 1, name: None, drivers: 2, time_left: 0.1, brake_spread: 1.0 };
        assert!(CommunityInsights::on_map(&gone, &map).is_none(), "turn 1 has a name: not found by number");
    }
}
