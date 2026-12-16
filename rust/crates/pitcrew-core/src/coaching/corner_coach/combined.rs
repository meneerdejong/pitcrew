//! Port of `Coaching/CornerCoach.Combined.cs`.
//!
//! Jack and the lap of the fastest corners (12 November 2026). The owner: "One player may have the fastest round but
//! he might not have the best corners ... We should be able to combine the fastest corners ... to create the fastest
//! theoretical lap. This should also work if there is only one player."
//!
//! Two laps, by the same rules ([`CombinedLap`]):
//!  - the driver's own: every lap of this session and of the earlier sessions with this car here, kept on a ten-metre
//!    grid ([`GridLap`]), cut at the corners of the map. It needs no server and no other driver;
//!  - everyone's: the night's file for this car and track ([`FieldLap`]), when the app has one and the night calls it
//!    good.
//!
//! Jack names them, he does not coach a corner from them (the corner he works on still comes from the driver's own
//! passes):
//!  - in the overview of a track, once, one sentence on what is possible here, the nearest first: the driver's own
//!    best corners together, else the fastest corners driven here, else the lap the car's limits allow
//!    (CornerCoach.CarLap);
//!  - when asked where the time is: the driver's own combined lap, and the piece where the fastest corners driven
//!    here are furthest ahead of his own best pass, clock against clock;
//!  - at the end of a session: today's best corners together against today's best lap.

use std::sync::Arc;

use super::{f, CornerCoach};
use crate::coaching::coach_messages::{CoachArg, CoachMessage, CornerCoachOutput};
use crate::coaching::combined_lap::{CombinedLap, GridLap};
use crate::coaching::corner_diagnosis::by_value;
use crate::coaching::field_lap::FieldLap;
use crate::coaching::track_corner_map::TrackTurn;

const MAX_GRID_LAPS: usize = 150;

impl<O: CornerCoachOutput> CornerCoach<O> {
    /// The best lap must leave this much to the combined lap before it is worth a sentence (s).
    pub const COMBINED_WORTH: f32 = 0.15;
    /// With fewer laps than this the best corners together say little yet.
    pub const COMBINED_MIN_LAPS: i32 = 4;
    /// A piece of everyone's lap must be this much quicker than the driver's own best pass of it (s).
    pub const FIELD_PIECE_WORTH: f32 = 0.2;
    /// More than this on one piece is not a way of driving it but something else (another layout, a pit lane).
    pub const FIELD_PIECE_MOST: f32 = 5.0;

    pub(super) fn reset_combined(&mut self) {
        self.grid_laps.clear();
        self.history_laps.clear();
        self.field_lap = None;
        self.grid_lap_next = i32::MIN;
        self.combined.clear();
    }

    /// The laps of the earlier sessions with this car here, in these conditions (the app reads them in the
    /// background).
    pub fn add_history_laps(&mut self, laps: impl IntoIterator<Item = GridLap>) {
        let before = self.history_laps.len();
        let mut laps: Vec<GridLap> = laps.into_iter().filter(|l| l.time > 0.0).collect();
        laps.sort_by(|a, b| by_value(&a.time, &b.time));
        self.history_laps.extend(laps.into_iter().take(CombinedLap::MAX_LAPS).map(Arc::new));
        if self.history_laps.len() > before {
            self.out
                .log(&format!("ronden uit eerdere sessies voor de beste bochten samen: {}", self.history_laps.len() - before));
        }
    }

    /// The conditions changed: the earlier sessions' laps are of the other weather (the app adds the right ones
    /// again).
    pub(super) fn forget_history_laps(&mut self) {
        self.history_laps.clear();
    }

    /// The night's lap of every driver's fastest corners for this car and track, or `None` for none.
    pub fn set_field_lap(&mut self, lap: Option<FieldLap>) {
        self.field_lap = lap.map(Arc::new);
        if let Some(lap) = &self.field_lap {
            self.out.log(&format!(
                "snelste bochten van alle rijders: {} tegen een beste ronde van {}, {} ronden van {} rijders, {}{}",
                f(lap.lap_time, 3),
                f(lap.best_lap_time, 3),
                lap.laps,
                lap.drivers,
                lap.trust,
                if lap.good() { "" } else { " (niet gebruikt)" }
            ));
        }
    }

    /// The night's lap of every driver's fastest corners, when Jack has one.
    pub fn field_lap(&self) -> Option<&Arc<FieldLap>> {
        self.field_lap.as_ref()
    }

    /// A lap is over the line: it is kept on the grid, with the laps before it that were not whole in the trace yet.
    /// The trace holds the last three laps; a lap with a jump in it (back to the pits) is never whole and is passed
    /// over.
    pub(super) fn note_grid_laps(&mut self, finished_lap: i32) {
        let Some(trace) = self.trace.as_ref() else {
            return;
        };
        for lap in self.grid_lap_next.max(finished_lap - 2)..=finished_lap {
            let Some(grid) = GridLap::from_trace(trace, lap, "session") else {
                if lap == finished_lap {
                    break; // its last metres are not on the grid yet: at the next line
                }
                self.grid_lap_next = lap + 1;
                continue;
            };
            self.grid_laps.push((self.wet, Arc::new(grid)));
            self.grid_lap_next = lap + 1;
        }
        if self.grid_laps.len() > MAX_GRID_LAPS {
            // The slowest go: a best corner is not in a cool-down lap
            let mut slowest = 0;
            for (i, lap) in self.grid_laps.iter().enumerate() {
                if by_value(&lap.1.time, &self.grid_laps[slowest].1.time).is_gt() {
                    slowest = i;
                }
            }
            self.grid_laps.remove(slowest);
        }
    }

    fn own_laps(&self, today_only: bool) -> Vec<Arc<GridLap>> {
        let mut laps: Vec<Arc<GridLap>> = self.grid_laps.iter().filter(|g| g.0 == self.wet).map(|g| Arc::clone(&g.1)).collect();
        if !today_only {
            laps.extend(self.history_laps.iter().cloned());
        }
        laps
    }

    /// The driver's own best corners as one lap: this session's laps and, unless `today_only`, those of the earlier
    /// sessions with this car here. `None` without a final map, without a valid lap, or with a piece never passed.
    pub fn own_combined(&mut self, today_only: bool) -> Option<Arc<CombinedLap>> {
        let map = self.final_map()?;
        let (session, history) = (self.grid_laps.len(), if today_only { 0 } else { self.history_laps.len() });
        if let Some(kept) = self.combined.get(&today_only) {
            if kept.0 == session && kept.1 == history && kept.2 == self.map_id {
                return kept.3.clone();
            }
        }
        let lap = CombinedLap::build(&self.own_laps(today_only), &CombinedLap::borders(&map)).map(Arc::new);
        self.combined.insert(today_only, (session, history, self.map_id, lap.clone()));
        if let Some(lap) = &lap {
            self.out.log(&format!(
                "beste bochten samen{}: {} tegen een beste ronde van {} ({} s, aansluiten {} s), {} stukken uit {} van {} ronden{}",
                if today_only { " (vandaag)" } else { "" },
                f(lap.lap_time, 3),
                f(lap.best_lap_time(), 3),
                f(lap.gain(), 3),
                f(lap.joins, 3),
                lap.pieces.len(),
                lap.laps_used(),
                lap.laps,
                if lap.thin() { ", dun" } else { "" }
            ));
        }
        lap
    }

    /// The own combined lap when it is worth naming: enough laps, every piece passed twice, and clearly under the best
    /// lap.
    pub(super) fn own_combined_worth(&mut self, today_only: bool) -> Option<Arc<CombinedLap>> {
        self.own_combined(today_only)
            .filter(|lap| !lap.thin() && lap.laps >= Self::COMBINED_MIN_LAPS && lap.gain() >= Self::COMBINED_WORTH)
    }

    /// The slowest corner of the map between two places on the lap: the corner a piece is about.
    fn turn_in(&self, from: f32, to: f32) -> Option<TrackTurn> {
        let map = self.map.as_ref()?;
        let mut span = map.forward(from, to);
        if span <= 0.0 {
            span = map.track_length;
        }
        let mut slowest: Option<&TrackTurn> = None;
        for turn in map.turns.iter().filter(|t| map.forward(from, t.apex) <= span) {
            if slowest.map_or(true, |s| by_value(&turn.min_speed_kph, &s.min_speed_kph).is_lt()) {
                slowest = Some(turn);
            }
        }
        slowest.cloned()
    }

    /// The corner of the piece where the driver's best lap leaves the most to his own combined lap, and how much (s).
    pub fn own_combined_most(&mut self) -> Option<(TrackTurn, f32)> {
        let lap = self.own_combined_worth(false)?;
        let piece = lap.most_gain()?;
        self.turn_in(piece.from, piece.to).map(|turn| (turn, piece.gain))
    }

    /// The sentence for the overview on the lap of the fastest corners: the driver's own when he has one worth naming,
    /// else everyone's when it lies under the lap Jack compares with. `None` for neither.
    pub(super) fn combined_lap_line(&mut self) -> Option<CoachMessage> {
        if let Some(own) = self.own_combined_worth(false) {
            return Some(
                CoachMessage::with(2, "tech-overview-combined")
                    .add("cc_ov_combined", vec![CoachArg::LapTimeValue(own.lap_time), CoachArg::Seconds(own.gain())]),
            );
        }
        let field = self.field_lap.as_ref().filter(|field| field.good())?;
        if self.rival_lap_time <= 0.0 || field.lap_time < self.rival_lap_time * (1.0 - Self::CAR_LAP_WORTH_SHARE) {
            return Some(CoachMessage::with(2, "tech-overview-combined").add("cc_ov_field", vec![CoachArg::LapTimeValue(field.lap_time)]));
        }
        None
    }

    /// The piece of the lap where the fastest corners driven here are furthest ahead of the driver's own best pass:
    /// its corner and the seconds, clock against clock on the night's own piece. `None` when the night's lap is not
    /// known or not good, the map is not final, or no piece has [`Self::FIELD_PIECE_WORTH`] in it.
    pub fn field_has_most(&self) -> Option<(TrackTurn, f32)> {
        let field = self.field_lap.as_ref().filter(|field| field.good())?;
        self.final_map()?;
        let laps = self.own_laps(false);
        if laps.is_empty() {
            return None;
        }
        let mut most: Option<(TrackTurn, f32)> = None;
        for piece in &field.pieces {
            let own = CombinedLap::quickest_pass(
                laps.iter().map(|lap| lap.as_ref()),
                (piece.from / GridLap::STEP).round_ties_even() as i32,
                (piece.to / GridLap::STEP).round_ties_even() as i32,
            );
            let loss = own - piece.time;
            if own.is_nan() || !(loss >= Self::FIELD_PIECE_WORTH) || loss > Self::FIELD_PIECE_MOST {
                continue;
            }
            let Some(turn) = self.turn_in(piece.from, piece.to) else {
                continue;
            };
            if most.as_ref().map_or(true, |m| loss > m.1) {
                most = Some((turn, loss));
            }
        }
        most
    }

    /// For the wrap at the end of the session: today's best corners together against today's best lap.
    pub(super) fn add_combined_wrap(&mut self, msg: &mut CoachMessage) {
        if let Some(today) = self.own_combined_worth(true) {
            msg.push("cc_wrap_combined", vec![CoachArg::LapTimeValue(today.lap_time), CoachArg::Seconds(today.gain())]);
        }
    }
}
