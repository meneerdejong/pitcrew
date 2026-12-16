//! Port of `SessionCorners.cs`.

use super::post_session_analyzer::{CornerAnalysisResult, CornerData};
use super::text::{average, compare, first_by, max, min};
use crate::storage::LocalTelemetryStore;
use pitcrew_core::coaching::{
    CoachReplay, CombinedLap, CornerDiagnosis, CornerRun, FindingKind, TrackCornerMap, TrackTurn,
};
use std::sync::Arc;

/// A session's corners the way Jack measures them: his corner map for the track (with the circuit's own corner
/// numbers, `load_coach_track_map`) and every pass of every corner (CoachReplay). One source for every corner number
/// PitCrew shows or says: Jack on track, the AI coaches' tools and the coaches' write-up (owner, 15 Oct 2026: Jack,
/// the drawer and the guides must all say the same corner number).
#[derive(Debug, Clone)]
pub struct SessionCorners {
    pub game: String,
    pub track: String,
    pub variation: String,
    pub length: f32,
    pub map: TrackCornerMap,
    pub runs: Vec<CornerRun>,

    /// The session's fastest corners joined into one lap ([`CombinedLap`], cut at this map's corners); `None` when
    /// the session has no valid lap or a piece nobody passed. The driver's own laps only: it needs no server.
    pub combined: Option<CombinedLap>,
}

impl SessionCorners {
    /// The corner of the piece where the best lap leaves the most to the combined lap, and how much (s); `None` for
    /// none.
    pub fn combined_most(&self) -> Option<(&TrackTurn, f32)> {
        let piece = self.combined.as_ref()?.most_gain()?;
        let mut span = self.map.forward(piece.from, piece.to);
        if span <= 0.0 {
            span = self.map.track_length;
        }
        let turn = first_by(self.map.turns.iter().filter(|t| self.map.forward(piece.from, t.apex) <= span), |t| {
            t.min_speed_kph
        })?;
        Some((turn, piece.gain))
    }

    /// `None` when the track has no corner map yet (Jack builds one from the first clean laps).
    pub fn measure(store: &LocalTelemetryStore, session_id: i32) -> Option<SessionCorners> {
        let (game, track, variation, info_length) = store.get_session_track_info(session_id)?;
        let map = store
            .load_coach_track_map(&game, &track, &variation)
            .or_else(|| store.load_coach_track_map_same_length(&game, &track, &variation, info_length))?;
        if map.turns.is_empty() {
            return None;
        }
        let length = if info_length > 0.0 { info_length } else { map.track_length };
        let samples = store.read_coach_samples(session_id);
        let trace = CoachReplay::replay(&samples, length);
        let runs = CoachReplay::measure_all(&trace, &map, "session");
        let laps: Vec<Arc<_>> = CoachReplay::grid_laps(&trace, "session").into_iter().map(Arc::new).collect();
        let combined = CombinedLap::build(&laps, &CombinedLap::borders(&map));
        Some(SessionCorners { game, track, variation, length, map, runs, combined })
    }

    /// The write-up's corner analysis from Jack's passes: per corner the clean passes, speeds, brake point and
    /// pressure, trail braking, and the time lost as the AI tool gives it (the typical clean pass against the best
    /// one).
    pub fn to_corner_analysis(&self) -> CornerAnalysisResult {
        let mut result = CornerAnalysisResult::default();
        let mut turns: Vec<&TrackTurn> = self.map.turns.iter().collect();
        turns.sort_by_key(|t| t.number);
        for turn in turns {
            let clean: Vec<&CornerRun> = self.runs.iter().filter(|r| r.turn_number == turn.number && r.valid()).collect();
            if clean.is_empty() {
                continue;
            }
            // Jack never measures against a pass made in another car's tow
            let best_at = first_by((0..clean.len()).filter(|i| !clean[*i].towed), |i| clean[*i].tech_time())
                .or_else(|| first_by(0..clean.len(), |i| clean[*i].tech_time()))
                .unwrap_or(0);
            let best = clean[best_at];
            let typical = median(clean.iter().map(|r| r.tech_time()));
            let braked: Vec<&CornerRun> = clean.iter().copied().filter(|r| r.brake_point.is_some()).collect();
            let avg = |values: &mut dyn Iterator<Item = f32>| average(values).unwrap_or(0.0);
            // The newest clean passes against the best, as Jack and the corner_stats tool judge them
            let findings: Vec<FindingKind> = if clean.len() >= 2 {
                let mut recent: Vec<&CornerRun> =
                    clean.iter().enumerate().filter(|(i, _)| *i != best_at).map(|(_, r)| *r).collect();
                recent.sort_by(|a, b| b.lap.cmp(&a.lap));
                recent.truncate(5);
                CornerDiagnosis::diagnose(&recent, best, turn, &self.map)
                    .into_iter()
                    .filter(|f| f.score >= 1.0)
                    .map(|f| f.kind)
                    .collect()
            } else {
                Vec::new()
            };
            result.corners.push(CornerData {
                corner_number: turn.number,
                passes: clean.len() as i32,
                avg_entry_speed: avg(&mut clean.iter().map(|r| r.entry_speed)) * 3.6,
                avg_apex_speed: avg(&mut clean.iter().map(|r| r.min_speed_kph())),
                avg_min_speed: avg(&mut clean.iter().map(|r| r.min_speed_kph())),
                avg_exit_speed: avg(&mut clean.iter().map(|r| r.exit_speed)) * 3.6,
                best_apex_time: best.tech_time(),
                avg_apex_time: typical,
                // Where braking starts, in metres from the line; 0 for a corner taken without braking
                avg_brake_distance: if braked.is_empty() {
                    0.0
                } else {
                    avg(&mut braked.iter().filter_map(|r| r.brake_point))
                },
                avg_brake_pressure: if braked.is_empty() { 0.0 } else { avg(&mut braked.iter().map(|r| r.peak_brake)) },
                avg_trail_braking: self.trail_share(&braked, best),
                avg_max_steering: 0.0,
                time_loss: if clean.len() >= 2 { typical - best.tech_time() } else { 0.0 },
                findings,
            });
        }
        let mut worst: Vec<CornerData> = result.corners.iter().filter(|c| c.passes >= 2).cloned().collect();
        worst.sort_by(|a, b| compare(b.time_loss, a.time_loss));
        worst.truncate(5);
        result.worst_corners = worst;
        // The fastest corners of the session as one lap, when it says something: every piece passed twice, and under
        // the best lap
        if let Some(combined) = self.combined.as_ref().filter(|c| !c.thin() && c.gain() >= 0.05) {
            result.combined_lap_time = combined.lap_time;
            result.combined_gain = combined.gain();
            result.combined_laps = combined.laps_used() as i32;
            if let Some((turn, seconds)) = self.combined_most() {
                result.combined_most_corner = turn.number;
                result.combined_most_gain = seconds;
            }
        }
        result
    }

    /// Trail braking as a share of the best pass's: how far past turn-in the typical pass stays on the brake, against
    /// the best pass (capped at 100 %). So it agrees with Jack's "released too early" (ReleaseTooEarly) under it in
    /// the write-up; counting the passes that trail-brake at all said "100 %" right above "hold the brake longer"
    /// (Donington 286, T9). A best pass with hardly any trail: the share of passes that trail-brake.
    fn trail_share(&self, braked: &[&CornerRun], best: &CornerRun) -> f32 {
        if braked.is_empty() {
            return 0.0;
        }
        let trail = |r: &CornerRun| -> Option<f32> {
            match (r.brake_release, r.turn_in) {
                (Some(release), Some(turn_in)) => Some(self.map.delta(turn_in, release)),
                _ => None,
            }
        };
        if let Some(best_trail) = trail(best).filter(|t| *t >= 5.0) {
            let trails: Vec<f32> = braked.iter().filter_map(|r| trail(r)).map(|x| max(0.0, x)).collect();
            return if trails.is_empty() { 0.0 } else { min(1.0, median(trails) / best_trail) };
        }
        braked.iter().filter(|r| trail(r).is_some_and(|t| t > 0.0)).count() as f32 / braked.len() as f32
    }
}

/// The middle of the values (the mean of the two in the middle for an even number). At least one value.
fn median(values: impl IntoIterator<Item = f32>) -> f32 {
    let mut sorted: Vec<f32> = values.into_iter().collect();
    sorted.sort_by(|a, b| compare(*a, *b));
    let n = sorted.len();
    if n % 2 == 1 {
        sorted[n / 2]
    } else {
        (sorted[n / 2 - 1] + sorted[n / 2]) / 2.0
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_median_is_the_middle_value_or_the_mean_of_the_two_middle_ones() {
        assert_eq!(median([3.0, 1.0, 2.0]), 2.0);
        assert_eq!(median([4.0, 1.0, 2.0, 3.0]), 2.5);
        assert_eq!(median([7.5]), 7.5);
    }
}
