//! Port of `Coaching/TrackVerdicts.cs`.

use serde_json::Value;

use super::field_lap::number;
use super::track_corner_map::{TrackCornerMap, TrackTurn};

/// One lap the game took: where the verdict fell (m along the lap) and the driver as a number (0: not known).
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct LostLap {
    pub at: f32,
    pub driver: i32,
}

/// A corner where the game takes laps: how many it took there, from how many drivers, and the share of all the laps
/// lost on this track (0..1). The turn is a copy of the map's, with its index in [`TrackCornerMap::turns`].
#[derive(Debug, Clone, PartialEq)]
pub struct LostLapSpot {
    pub turn: TrackTurn,
    pub turn_index: usize,
    pub lost: i32,
    pub drivers: i32,
    pub share: f32,
}

/// Where this game takes the lap on this track (13 November 2026). Every game judges track limits its own way and none
/// says how; the archive's night counts it (Server/tools/archive/track_limits.py): per game, track and layout every
/// lap that turned invalid in the middle of a lap, with its place and its driver as a number, and how often all four
/// wheels off the road cost the lap. Read from %LOCALAPPDATA%\PitCrew\Reference\track-limits\ (index.json lists the
/// layouts by the names the game gives); on the owner's game PC that folder is a link into the archive.
///
/// The file is about a game on a track, not about a car, and it holds no names. Jack lays the lost laps on his own
/// corners ([`spots`](Self::spots)) and names a corner only when it stands out and more than one driver lost a lap
/// there: one driver who keeps losing laps in one place is his habit, several are the game's line.
#[derive(Debug, Clone, PartialEq)]
pub struct TrackVerdicts {
    pub game: String,
    pub track: String,
    pub variation: String,
    pub track_length: f32,
    /// The laps the game judged (sessions without a verdict are not in it), and how many of them it took.
    pub laps: i32,
    pub lost: i32,
    /// Drivers with a session on this layout.
    pub drivers: i32,
    /// Every lap lost: where the verdict fell (m along the lap) and whose lap it was.
    pub lost_at: Vec<LostLap>,
    /// Excursions with all four wheels off the road that kept the lap, and that lost it. Both 0 where nothing tells
    /// how many wheels were off.
    pub four_kept: i32,
    pub four_lost: i32,
}

impl TrackVerdicts {
    /// Fewer laps lost than this on the whole layout say nothing yet about where.
    pub const MIN_LOST: i32 = 10;
    /// A corner is a place where the game takes laps from this many of them, lost by this many drivers.
    pub const MIN_SPOT_LOST: i32 = 4;
    pub const MIN_SPOT_DRIVERS: i32 = 2;
    /// ... and with this share of all the laps lost here, or a quarter more than an even spread over the corners when
    /// that is more (six corners: 21 %; from nine corners on the 15 % decides). Tried and dropped on 13 November:
    /// twice what the middle corner loses. On Cascavel in Automobilista 2 four of the six corners take 107 of the 112
    /// lost laps between them, the middle corner is one of the four, and nothing stood out at all.
    pub const MIN_SPOT_SHARE: f32 = 0.15;
    pub const SPOT_OVER_EVEN: f32 = 1.25;
    /// A lap lost further than this past a corner's exit (m) is lost on the straight, not in the corner.
    pub const AFTER_EXIT: f32 = 150.0;
    /// Fewer excursions with all four wheels off than this give no share worth saying.
    pub const MIN_FOUR_OFF: i32 = 20;
    /// Fewer laps than this were not enough to say anything about a track.
    pub const MIN_LAPS: i32 = 20;

    /// Enough laps to say something about this track at all.
    pub fn known(&self) -> bool {
        self.laps >= Self::MIN_LAPS
    }

    /// The share of the laps driven that the game took (0..1).
    pub fn lost_share(&self) -> f32 {
        if self.laps > 0 {
            (self.lost as f32 / self.laps as f32).min(1.0)
        } else {
            0.0
        }
    }

    /// How often all four wheels off the road cost the lap (0..1), or `None` with too few of them to tell.
    pub fn four_off_lost_share(&self) -> Option<f32> {
        if self.four_kept + self.four_lost >= Self::MIN_FOUR_OFF {
            Some(self.four_lost as f32 / (self.four_kept + self.four_lost) as f32)
        } else {
            None
        }
    }

    /// The night's file for one game, track and layout, or `None` when it is not one or the game gave no verdict
    /// there.
    pub fn parse(root: &Value) -> Option<TrackVerdicts> {
        let count = |f: f32| if f.is_nan() || f < 0.0 { 0 } else { f.min(10_000_000.0) as i32 };
        let text = |e: &Value, key: &str| e.get(key).and_then(Value::as_str).unwrap_or("").to_string();
        if !root.is_object() || number(root, "version") != 1.0 {
            return None;
        }
        if root.get("verdict_known") != Some(&Value::Bool(true)) {
            return None;
        }
        // A file from before the lost laps were kept one by one says where per 100 m only: not laid on corners here
        let list = root.get("lost_at")?.as_array()?;
        let length = number(root, "track_length");
        if !(length >= 300.0) {
            return None;
        }
        let mut lost_at = Vec::new();
        for e in list {
            if lost_at.len() >= 20000 {
                break;
            }
            let Some(pair) = e.as_array().filter(|p| p.len() >= 2 && p[0].is_number() && p[1].is_number()) else {
                continue;
            };
            let at = pair[0].as_f64().map_or(f32::NAN, |v| v as f32);
            if !at.is_finite() || at < 0.0 || at > length * 1.01 {
                continue;
            }
            let who = pair[1].as_i64().and_then(|w| i32::try_from(w).ok()).filter(|&w| w > 0).unwrap_or(0);
            lost_at.push(LostLap { at: at.min(length), driver: who });
        }
        let (mut kept, mut lost) = (0, 0);
        if !text(root, "wheels_from").is_empty() {
            if let Some(four) = root.get("four_off") {
                kept = count(number(four, "kept"));
                lost = count(number(four, "lost"));
            }
        }
        Some(TrackVerdicts {
            game: text(root, "game"),
            track: text(root, "track"),
            variation: text(root, "variation"),
            track_length: length,
            laps: count(number(root, "laps_judged")),
            lost: lost_at.len() as i32,
            drivers: count(number(root, "drivers")),
            lost_at,
            four_kept: kept,
            four_lost: lost,
        })
    }

    /// The corners where this game takes laps, most first: each lost lap goes to the corner whose stretch it fell in
    /// (from just before its brake point to the next corner's, as Jack times a corner), unless it fell far past the
    /// exit; the parts of a chicane count as one corner. A corner is named only when it stands out (see the
    /// constants). Empty when the map is not of this layout, or nothing stands out.
    pub fn spots(&self, map: Option<&TrackCornerMap>) -> Vec<LostLapSpot> {
        let per_corner = self.per_corner(map);
        if per_corner.is_empty() || self.lost < Self::MIN_LOST {
            return Vec::new();
        }
        let share = Self::MIN_SPOT_SHARE.max(Self::SPOT_OVER_EVEN / per_corner.len() as f32);
        let mut spots: Vec<LostLapSpot> = per_corner
            .into_iter()
            .filter(|s| s.lost >= Self::MIN_SPOT_LOST && s.drivers >= Self::MIN_SPOT_DRIVERS && s.share >= share)
            .collect();
        spots.sort_by(|a, b| {
            b.lost.cmp(&a.lost).then(a.turn.start.partial_cmp(&b.turn.start).unwrap_or(std::cmp::Ordering::Equal))
        });
        spots
    }

    /// Every corner of the map (a chicane once, as its first part) with the laps the game took there, in the order
    /// driven: also the corners where it took none. Empty when the map is not of this layout. Laps lost on a straight
    /// are in none of them, so the shares need not add up to one.
    pub fn per_corner(&self, map: Option<&TrackCornerMap>) -> Vec<LostLapSpot> {
        let Some(map) = map.filter(|m| !m.turns.is_empty() && m.track_length > 0.0) else {
            return Vec::new();
        };
        if (map.track_length - self.track_length).abs() > 25.0f32.max(0.01 * self.track_length) {
            return Vec::new(); // another layout
        }
        let scale = map.track_length / self.track_length;
        // Per turn: the laps lost there and the drivers who lost them
        let mut per_turn: Vec<(i32, Vec<i32>)> = vec![(0, Vec::new()); map.turns.len()];
        for lap in &self.lost_at {
            let Some(turn) = Self::turn_index_of(map, lap.at * scale) else { continue };
            let seen = &mut per_turn[turn];
            if !seen.1.contains(&lap.driver) {
                seen.1.push(lap.driver);
            }
            seen.0 += 1;
        }
        map.turns
            .iter()
            .enumerate()
            .filter(|(_, t)| t.group_part <= 1)
            .map(|(i, t)| {
                let (lost, drivers) = &per_turn[i];
                LostLapSpot {
                    turn: t.clone(),
                    turn_index: i,
                    lost: *lost,
                    drivers: drivers.len() as i32,
                    share: if *lost > 0 && self.lost > 0 { *lost as f32 / self.lost as f32 } else { 0.0 },
                }
            })
            .collect()
    }

    /// The corner a place on the lap belongs to (the first part of its chicane), or `None` on a straight.
    pub fn turn_of(map: &TrackCornerMap, lap_distance: f32) -> Option<&TrackTurn> {
        Self::turn_index_of(map, lap_distance).map(|i| &map.turns[i])
    }

    /// [`turn_of`](Self::turn_of) as the turn's index in [`TrackCornerMap::turns`].
    pub fn turn_index_of(map: &TrackCornerMap, lap_distance: f32) -> Option<usize> {
        let n = map.turns.len();
        for i in 0..n {
            let turn = &map.turns[i];
            let stretch = if n == 1 {
                map.track_length
            } else {
                map.forward(turn.segment_start, map.turns[(i + 1) % n].segment_start)
            };
            let into = map.forward(turn.segment_start, lap_distance);
            if into >= stretch {
                continue;
            }
            if into > map.forward(turn.segment_start, turn.end) + Self::AFTER_EXIT {
                return None;
            }
            return Some(if turn.group_part > 1 {
                let back = (turn.group_part - 1) as i64;
                (((i as i64 - back) % n as i64 + n as i64) % n as i64) as usize
            } else {
                i
            });
        }
        None
    }
}

#[cfg(test)]
mod tests {
    //! tools/lost-laps-test: a track of 6000 m with eight corners; the third and fourth are one chicane (seven corners
    //! to the driver).
    use super::*;
    use serde_json::json;

    const LENGTH: f32 = 6000.0;

    fn turn(number: i32, start: f32, end: f32, part: i32, size: i32) -> TrackTurn {
        TrackTurn {
            // A corner's stretch starts just before its brake point; the second part of a chicane starts where the
            // first ends
            number,
            start,
            end,
            apex: (start + end) / 2.0,
            segment_start: if part > 1 { start - 15.0 } else { start - 120.0 },
            braked: true,
            min_speed_kph: 90.0,
            group_part: part,
            group_size: size,
            grouped_with_next: part == 1,
            ..Default::default()
        }
    }

    fn map() -> TrackCornerMap {
        TrackCornerMap {
            track_length: LENGTH,
            turns: vec![
                turn(1, 300.0, 400.0, 0, 0),
                turn(2, 1000.0, 1100.0, 0, 0),
                turn(3, 1900.0, 1960.0, 1, 2),
                turn(4, 1990.0, 2050.0, 2, 2),
                turn(5, 3200.0, 3320.0, 0, 0),
                turn(6, 3900.0, 4000.0, 0, 0),
                turn(7, 4600.0, 4700.0, 0, 0),
                turn(8, 5300.0, 5400.0, 0, 0),
            ],
            ..Default::default()
        }
    }

    struct File {
        lost: Vec<(f64, i32)>,
        laps: i32,
        kept: i32,
        four_lost: i32,
        wheels: Option<&'static str>,
        verdict: bool,
        with_lost_at: bool,
        length: f64,
        version: i32,
    }

    fn file(lost: Vec<(f64, i32)>) -> File {
        File { lost, laps: 200, kept: 0, four_lost: 0, wheels: Some("terrain"), verdict: true, with_lost_at: true, length: LENGTH as f64, version: 1 }
    }

    fn read(f: File) -> Option<TrackVerdicts> {
        let mut doc = json!({
            "version": f.version, "game": "Made Up Sim", "track": "Made Up Ring", "variation": "GP", "drivers": 6,
            "track_length": f.length, "laps": f.laps + 10, "laps_judged": f.laps, "verdict_known": f.verdict, "lost": f.lost.len(),
            "wheels_from": f.wheels, "four_off": {"kept": f.kept, "lost": f.four_lost, "lost_share": null},
            "edge_points": null,
        });
        if f.with_lost_at {
            doc["lost_at"] = f.lost.iter().map(|l| json!([l.0, l.1])).collect();
        }
        TrackVerdicts::parse(&doc)
    }

    fn many(at: f64, count: usize, drivers: &[i32]) -> Vec<(f64, i32)> {
        (0..count).map(|i| (at + i as f64 * 1.5, drivers[i % drivers.len()])).collect()
    }

    fn all(parts: &[Vec<(f64, i32)>]) -> Vec<(f64, i32)> {
        parts.concat()
    }

    fn busy() -> Vec<(f64, i32)> {
        all(&[many(1040.0, 12, &[1, 2, 3]), many(2010.0, 8, &[2, 4]), many(3260.0, 3, &[5]), vec![(700.0, 1), (2700.0, 3)]])
    }

    #[test]
    fn the_nights_file_reads() {
        let read_busy = read(File { kept: 90, four_lost: 10, ..file(busy()) }).expect("the file");
        assert_eq!((read_busy.laps, read_busy.lost, read_busy.drivers, read_busy.lost_at.len()), (200, 25, 6, 25));
        assert!(read_busy.known() && read_busy.game == "Made Up Sim" && read_busy.variation == "GP");
        assert!((read_busy.lost_share() - 0.125).abs() < 1e-4);
        assert!((read_busy.four_off_lost_share().unwrap() - 0.1).abs() < 1e-4);
        // Too few four-wheel excursions give no share; where nothing tells how many wheels were off there is none
        assert_eq!(read(File { kept: 9, four_lost: 10, ..file(busy()) }).unwrap().four_off_lost_share(), None);
        let no_wheels = read(File { kept: 90, four_lost: 10, wheels: None, ..file(busy()) }).unwrap();
        assert!(no_wheels.four_off_lost_share().is_none() && no_wheels.four_kept == 0);
        // A game that gave no verdict there, a file from before the lost laps were kept one by one, another version
        assert!(read(File { verdict: false, ..file(busy()) }).is_none());
        assert!(read(File { with_lost_at: false, ..file(busy()) }).is_none());
        assert!(read(File { version: 2, ..file(busy()) }).is_none());
        assert!(read(File { length: 250.0, ..file(busy()) }).is_none());
        // A place that is not on the lap is left out
        assert_eq!(read(file(all(&[busy(), vec![(99999.0, 1), (-5.0, 1)]]))).unwrap().lost, 25);
        // A handful of laps is not enough to say anything
        assert!(!read(File { laps: 12, ..file(busy()) }).unwrap().known());
        // A driver that is no whole number above nothing is not known
        let odd = TrackVerdicts::parse(&json!({"version": 1, "verdict_known": true, "track_length": 6000,
            "lost_at": [[100.0, 2.5], [200, -3], [300, "x"], [400], "no", [6050, 7]]}))
        .unwrap();
        assert_eq!(odd.lost_at, vec![LostLap { at: 100.0, driver: 0 }, LostLap { at: 200.0, driver: 0 }, LostLap { at: 6000.0, driver: 7 }]);
        assert_eq!((odd.laps, odd.lost_share()), (0, 0.0));
    }

    #[test]
    fn a_place_on_the_lap_and_its_corner() {
        let map = map();
        let number = |d: f32| TrackVerdicts::turn_of(&map, d).map(|t| t.number);
        assert_eq!((number(350.0), number(1050.0)), (Some(1), Some(2)), "in a corner: that corner");
        assert_eq!(number(200.0), Some(1), "in the braking zone before it");
        assert_eq!(number(1100.0 + 140.0), Some(2), "running wide on the way out");
        assert_eq!((number(1100.0 + 200.0), number(2700.0)), (None, None), "far down the straight after it");
        assert_eq!((number(2020.0), number(2100.0)), (Some(3), Some(3)), "the second part of a chicane counts as its first");
        assert_eq!(number(50.0), None, "before the first brake point: the last corner's stretch, too far past it");
        assert_eq!(number(3400.0), Some(5));
        assert_eq!(TrackVerdicts::turn_index_of(&map, 2020.0), Some(2));
    }

    #[test]
    fn which_corners_stand_out() {
        let map = map();
        let read_busy = read(File { kept: 90, four_lost: 10, ..file(busy()) }).unwrap();
        let spots = read_busy.spots(Some(&map));
        assert_eq!(spots.len(), 2);
        assert_eq!((spots[0].turn.number, spots[0].lost, spots[0].drivers), (2, 12, 3), "the one with the most lost laps first");
        assert_eq!((spots[1].turn.number, spots[1].turn_index, spots[1].lost, spots[1].drivers), (3, 2, 8, 2));
        assert!((spots[0].share - 12.0 / 25.0).abs() < 1e-4, "the share is of all the laps lost on the track");
        // One driver who keeps losing laps in one place is his habit, not the game's
        assert!(read(file(all(&[many(1040.0, 14, &[7]), many(3260.0, 2, &[1, 2])]))).unwrap().spots(Some(&map)).is_empty());
        // A few laps lost on the whole track say nothing about where
        assert!(read(file(many(1040.0, 8, &[1, 2, 3]))).unwrap().spots(Some(&map)).is_empty());
        let even: Vec<(f64, i32)> =
            [350.0, 1040.0, 2010.0, 3260.0, 3950.0, 4650.0, 5350.0].iter().flat_map(|&at| many(at, 4, &[1, 2])).collect();
        assert!(read(file(even)).unwrap().spots(Some(&map)).is_empty(), "spread evenly over the corners");
        // With few corners a share of 15 % is nothing special: a corner has to take a quarter more than its even part
        let few = TrackCornerMap {
            track_length: LENGTH,
            turns: vec![turn(1, 300.0, 400.0, 0, 0), turn(2, 1000.0, 1100.0, 0, 0), turn(3, 3200.0, 3320.0, 0, 0), turn(4, 5300.0, 5400.0, 0, 0)],
            ..Default::default()
        };
        let nearly_even = all(&[many(350.0, 7, &[1, 2]), many(1040.0, 7, &[1, 2]), many(3260.0, 6, &[1, 2]), many(5350.0, 5, &[1, 2])]);
        assert!(read(file(nearly_even)).unwrap().spots(Some(&few)).is_empty());
        let one_peak = all(&[many(350.0, 12, &[1, 2]), many(1040.0, 5, &[1, 2]), many(3260.0, 4, &[1, 2]), many(5350.0, 4, &[1, 2])]);
        let single = read(file(one_peak)).unwrap().spots(Some(&few));
        assert!(single.len() == 1 && single[0].turn.number == 1);

        // Every corner is weighed, a chicane once, also the corners where no lap was lost
        let every = read_busy.per_corner(Some(&map));
        assert_eq!(every.iter().map(|s| s.turn.number).collect::<Vec<_>>(), [1, 2, 3, 5, 6, 7, 8]);
        assert_eq!(every.iter().map(|s| s.lost).collect::<Vec<_>>(), [0, 12, 8, 3, 0, 0, 0]);
        assert_eq!((every[0].drivers, every[0].share, every[3].drivers), (0, 0.0, 1));
        // A map of another layout gets nothing; a few metres of difference in length is the same layout
        assert!(read(File { length: 6600.0, ..file(busy()) }).unwrap().spots(Some(&map)).is_empty());
        assert!(read_busy.spots(None).is_empty());
        let mut longer = map.clone();
        longer.track_length = 6012.0;
        assert_eq!(read_busy.spots(Some(&longer)).len(), 2);
    }
}
