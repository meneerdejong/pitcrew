//! Port of `Coaching/TrackOverview.cs`.

use super::text::fixed;
use super::track_corner_map::{TrackCornerMap, TrackTurn};

/// The whole lap at a glance for Jack. An exit matters for the full length of the following
/// straight, including any part after crossing the line. CornerRun.TechTime already covers
/// its first 250 metres. [`weight`](Self::weight) lets the rest count when picking a focus.
///
/// The C# overview holds its map and the turns themselves; here the turns are their indices in
/// [`TrackCornerMap::turns`] and the map is passed to what needs it (the map the overview was built from).
#[derive(Debug, Clone, PartialEq)]
pub struct TrackOverview {
    /// Two or more corners in succession, in the order driven; flat kinks only count inside a sequence of real
    /// corners.
    pub sequences: Vec<Vec<usize>>,
    /// The real corner leading onto the longest straight of at least 400 m.
    pub key_turn: Option<usize>,
    /// The corner before [`key_turn`](Self::key_turn), when it is close enough to decide where the car is for it.
    pub setup_turn: Option<usize>,
    /// Corners other than the key corner with a long straight after them, longest straight first: (turn, metres).
    pub key_exits: Vec<(usize, f32)>,
}

impl TrackOverview {
    /// Corners closer than this (end of one to the start of the next, metres) are driven as one sequence.
    pub const SEQUENCE_GAP: f32 = 120.0;
    /// A straight at least this long after a corner makes its exit one that counts.
    pub const KEY_STRAIGHT: f32 = 400.0;
    /// A preceding corner sets up the key corner when it ends at most this far before it.
    pub const SETUP_GAP: f32 = 250.0;

    /// Metres from the end of a corner to the start of the next one.
    pub fn straight_after(map: &TrackCornerMap, turn: usize) -> f32 {
        map.forward(map.turns[turn].end, map.turns[map.next_index(turn)].start)
    }

    /// How much a second lost in this corner matters for choosing what to work on: 1 for most corners, more for an
    /// exit onto a long straight (up to 1.4 for a kilometre), and a bonus for the setup turn. The loss Jack names
    /// stays the measured one; this only orders the corners.
    pub fn weight(&self, map: &TrackCornerMap, turn: usize) -> f32 {
        if map.turns[turn].flat() {
            return 1.0;
        }
        let straight = Self::straight_after(map, turn);
        let mut w = 1.0 + ((straight - 250.0) / 1875.0).clamp(0.0, 0.4);
        if Some(turn) == self.setup_turn {
            w += 0.1;
        }
        w
    }

    pub fn build(map: Option<&TrackCornerMap>) -> Option<TrackOverview> {
        let map = map.filter(|m| m.turns.len() >= 2)?;
        let turns = &map.turns;
        let n = turns.len();

        // Sequences: chains of corners with less than SequenceGap between them (or linked: no full throttle in
        // between). A chain may wrap past the line (the last corners into the first): it starts at a corner whose
        // predecessor is apart.
        let joined = |i: usize| {
            // turn i and the one after it
            let (a, b) = (&turns[i], &turns[(i + 1) % n]);
            b.linked || a.grouped_with_next || map.forward(a.end, b.start) < Self::SEQUENCE_GAP
        };
        let mut sequences: Vec<Vec<usize>> = Vec::new();
        if let Some(start_at) = (0..n).find(|&i| !joined((i + n - 1) % n)) {
            for k in 0..n {
                let i = (start_at + k) % n;
                if joined((i + n - 1) % n) && !sequences.is_empty() && k > 0 {
                    sequences.last_mut().unwrap().push(i);
                } else {
                    sequences.push(vec![i]);
                }
            }
        }
        // Only chains with at least two real corners (a flat kink before a hairpin is no sequence to drive as one).
        // One named complex (Imola's Tamburello, three turns of one name) is already one corner to the driver.
        let same_name = |a: &TrackTurn, b: &TrackTurn| a.name.is_some() && a.name == b.name;
        sequences.retain(|s| {
            s.iter().filter(|&&t| !turns[t].flat()).count() >= 2 && !same_name(&turns[s[0]], &turns[s[s.len() - 1]])
        });

        let real: Vec<usize> = (0..n).filter(|&t| !turns[t].flat()).collect();
        // max_by takes the later corner on a tie, as in Jack's lap overview.
        let key = real
            .iter()
            .copied()
            .filter(|&t| Self::straight_after(map, t) >= Self::KEY_STRAIGHT)
            .max_by(|&a, &b| Self::straight_after(map, a).total_cmp(&Self::straight_after(map, b)));
        let mut setup = None;
        if let Some(key) = key.filter(|_| real.len() >= 3) {
            // A chicane counts as one corner. Its setup turn may be across the line.
            let mut first = key;
            for _ in 0..n {
                if turns[first].group_part <= 1 {
                    break;
                }
                first = map.previous_index(first);
            }
            if let Some(at) = real.iter().position(|&t| t == first) {
                let before = real[(at + real.len() - 1) % real.len()];
                if before != key
                    && map.forward(turns[before].end, turns[first].start) <= Self::SETUP_GAP
                    && !same_name(&turns[before], &turns[key])
                {
                    setup = Some(before);
                }
            }
        }

        let mut key_exits: Vec<(usize, f32)> = real
            .iter()
            .filter(|&&t| Some(t) != key)
            .map(|&t| (t, Self::straight_after(map, t)))
            .filter(|x| x.1 >= Self::KEY_STRAIGHT)
            .collect();
        key_exits.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap_or(std::cmp::Ordering::Equal));
        Some(TrackOverview { sequences, key_turn: key, setup_turn: setup, key_exits })
    }

    /// One line for the logs (the C# `ToString`, in the words it uses).
    pub fn describe(&self, map: &TrackCornerMap) -> String {
        let number = |turn: Option<usize>| turn.map_or("-".to_string(), |t| map.turns[t].number.to_string());
        let sequences: Vec<String> = self
            .sequences
            .iter()
            .map(|s| format!("T{}-T{}", map.turns[s[0]].number, map.turns[s[s.len() - 1]].number))
            .collect();
        let exits: Vec<String> =
            self.key_exits.iter().map(|k| format!("T{}:{}m", map.turns[k.0].number, fixed(k.1 as f64, 0))).collect();
        format!(
            "{} bochten; reeksen {}; sleutel T{} ({} m), opzet T{}; uitgangen {}",
            map.turns.len(),
            sequences.join(" "),
            number(self.key_turn),
            fixed(self.key_turn.map_or(0.0, |t| Self::straight_after(map, t)) as f64, 0),
            number(self.setup_turn),
            exits.join(" ")
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn turn(number: i32, start: f32, end: f32) -> TrackTurn {
        TrackTurn { number, start, end, apex: (start + end) / 2.0, braked: true, ..Default::default() }
    }

    /// A lap of 5 km: a hairpin, a long straight, a sequence of three (the middle one a flat kink), a named complex
    /// of two, a corner that sets up the last chicane, and the chicane before the line.
    fn map() -> TrackCornerMap {
        let mut turns = vec![
            turn(1, 300.0, 400.0),
            turn(2, 1500.0, 1600.0),
            turn(3, 1650.0, 1700.0),
            turn(4, 1780.0, 1850.0),
            turn(5, 2500.0, 2600.0),
            turn(6, 2650.0, 2750.0),
            turn(7, 4000.0, 4100.0),
            turn(8, 4300.0, 4360.0),
            turn(9, 4390.0, 4450.0),
        ];
        turns[2].braked = false; // the flat kink
        turns[4].name = Some("Complex".into());
        turns[5].name = Some("Complex".into());
        turns[7].grouped_with_next = true;
        turns[8].braked = false;
        turns[8].linked = true;
        let mut map = TrackCornerMap { track_length: 5000.0, turns, ..Default::default() };
        map.assign_group_parts();
        map
    }

    #[test]
    fn the_lap_at_a_glance() {
        let map = map();
        let overview = TrackOverview::build(Some(&map)).expect("an overview");
        // The named complex is one corner to the driver; the chicane and the three in succession are sequences
        assert_eq!(overview.sequences, vec![vec![1, 2, 3], vec![7, 8]]);
        assert_eq!(overview.key_turn, Some(5), "the exit onto the 1250 m straight");
        assert_eq!(overview.setup_turn, None, "both parts of the named complex are one corner");
        assert_eq!(overview.key_exits, vec![(0, 1100.0), (8, 850.0), (3, 650.0)]);
        assert_eq!(TrackOverview::straight_after(&map, 8), 850.0);

        // Only the length of the straight and the setup role affect the weighting.
        let weight = |turn: usize| overview.weight(&map, turn);
        assert!((weight(0) - (1.0 + 850.0 / 1875.0_f32).min(1.4)).abs() < 1e-6);
        assert_eq!(weight(1), 1.0, "50 m to the next corner");
        assert_eq!(weight(2), 1.0, "a flat kink");
        assert!((weight(5) - 1.4).abs() < 1e-6);
        assert_eq!(weight(6), 1.0);
        assert!((weight(8) - (1.0 + 600.0 / 1875.0)).abs() < 1e-6);
        assert_eq!(
            overview.describe(&map),
            "9 bochten; reeksen T2-T4 T8-T9; sleutel T6 (1250 m), opzet T-; uitgangen T1:1100m T9:850m T4:650m"
        );
    }

    #[test]
    fn what_is_no_overview_or_no_setup() {
        assert!(TrackOverview::build(None).is_none());
        let one = TrackCornerMap { track_length: 3000.0, turns: vec![turn(1, 300.0, 400.0)], ..Default::default() };
        assert!(TrackOverview::build(Some(&one)).is_none());

        // Two corners far apart: no sequences, no setup (too few real corners), and the first is a key exit
        let two = TrackCornerMap { track_length: 3000.0, turns: vec![turn(1, 300.0, 400.0), turn(2, 2000.0, 2100.0)], ..Default::default() };
        let overview = TrackOverview::build(Some(&two)).unwrap();
        assert!(overview.sequences.is_empty() && overview.setup_turn.is_none());
        assert_eq!((overview.key_turn, overview.key_exits.clone()), (Some(0), vec![(1, 1200.0)]));

        // Flat corners cannot be the key exit, even with a long straight.
        let mut flat = two.clone();
        flat.turns.iter_mut().for_each(|t| t.braked = false);
        let overview = TrackOverview::build(Some(&flat)).unwrap();
        assert!(overview.key_turn.is_none() && overview.key_exits.is_empty());
        assert_eq!(overview.describe(&flat), "2 bochten; reeksen ; sleutel T- (0 m), opzet T-; uitgangen ");

        // Every corner joined to the next all round the lap: no place for a chain to begin, so none
        let ring = TrackCornerMap {
            track_length: 400.0,
            turns: vec![turn(1, 0.0, 50.0), turn(2, 100.0, 150.0), turn(3, 200.0, 250.0), turn(4, 300.0, 350.0)],
            ..Default::default()
        };
        let overview = TrackOverview::build(Some(&ring)).unwrap();
        assert!(overview.sequences.is_empty());
        assert!(overview.key_turn.is_none());
    }

    #[test]
    fn setup_wraps_at_the_line_and_ties_favour_the_later_turn() {
        let mut map = TrackCornerMap {
            track_length: 2000.0,
            turns: vec![turn(1, 50.0, 100.0), turn(2, 1100.0, 1200.0), turn(3, 1800.0, 1900.0)],
            ..Default::default()
        };
        let overview = TrackOverview::build(Some(&map)).unwrap();
        assert_eq!((overview.key_turn, overview.setup_turn), (Some(0), Some(2)));
        assert_eq!(overview.weight(&map, 2), 1.1);

        map.turns[1] = turn(2, 900.0, 1000.0);
        let overview = TrackOverview::build(Some(&map)).unwrap();
        assert_eq!((overview.key_turn, overview.setup_turn), (Some(1), None));

        let mut chicane = self::map();
        chicane.track_length = 5500.0;
        let overview = TrackOverview::build(Some(&chicane)).unwrap();
        assert_eq!((overview.key_turn, overview.setup_turn), (Some(8), Some(6)));
    }
}
