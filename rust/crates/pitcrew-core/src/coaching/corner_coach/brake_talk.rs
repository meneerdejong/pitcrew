//! Jack's short lesson after a scored braking zone (CornerCoach.BrakeTalk.cs).
use super::*;
use crate::coaching::{BrakeZoneResult, BrakeZoneVerdict};

pub(super) const TOPIC: &str = "tech-brake";
pub(super) const LIFE: f32 = 15.0;
const CORRECTION_GAP: f32 = 15.0;
const PRAISE_GAP: f32 = 8.0;
const REPEAT_LAPS: i32 = 3;

#[derive(Default)]
pub(super) struct BrakeTalk {
    said: HashMap<i32, (BrakeZoneVerdict, i32)>,
    previous: HashMap<i32, BrakeZoneVerdict>,
    last_time: Option<f32>,
}

impl<O: CornerCoachOutput> CornerCoach<O> {
    pub fn brake_zone_done(&mut self, zone: BrakeZoneResult) -> Option<&'static str> {
        use BrakeZoneVerdict as V;
        if self.mode != CoachMode::Technique || self.is_focus_part(zone.turn) {
            return None;
        }
        let map = self.final_map()?;
        let turn = map.turn_by_number(zone.turn)?;
        let lap = self.trace.as_ref()?.lap_index();
        let verdict = zone.verdict();
        let feedback = &mut self.brake_talk;
        let before = feedback
            .previous
            .insert(zone.turn, verdict)
            .unwrap_or(V::None);
        let gap = if verdict == V::Good {
            PRAISE_GAP
        } else {
            CORRECTION_GAP
        };
        if verdict == V::None || feedback.last_time.is_some_and(|t| self.clock - t < gap) {
            return None;
        }
        let better = verdict == V::Good && !matches!(before, V::None | V::Good);
        if !better
            && feedback
                .said
                .get(&zone.turn)
                .is_some_and(|&(v, l)| verdict == v && lap - l < REPEAT_LAPS)
        {
            return None;
        }
        let turn_ref = TurnRef::short(turn, &map);
        let mut message = CoachMessage::with(5, TOPIC);
        message.max_delay = LIFE;
        message.about = Some(turn_ref.clone());
        let mut args = vec![turn_ref.into()];
        let key = match verdict {
            V::Good => {
                args.push(CoachArg::Percent((zone.score * 100.0).round_ties_even()));
                if better {
                    "cc_bt_better"
                } else {
                    "cc_bt_good"
                }
            }
            V::Early => {
                args.push(CoachArg::Meters(zone.early_metres.unwrap_or_default()));
                "cc_bt_early"
            }
            V::Late => {
                args.push(CoachArg::Meters(zone.late_metres.unwrap_or_default()));
                "cc_bt_late"
            }
            V::Soft | V::Hard => {
                args.push(CoachArg::Percent(
                    (zone.peak * 20.0).round_ties_even() * 5.0,
                ));
                if verdict == V::Soft {
                    "cc_bt_soft"
                } else {
                    "cc_bt_hard"
                }
            }
            V::ReleaseEarly => "cc_bt_release_early",
            V::ReleaseLate => "cc_bt_release_late",
            V::None => return None,
        };
        message.push(key, args);
        self.enqueue(message);
        self.brake_talk.said.insert(zone.turn, (verdict, lap));
        self.brake_talk.last_time = Some(self.clock);
        let metres = |distance: Option<f32>| distance.map(|m| f(m, 0)).unwrap_or_default();
        let pct = |share: f32| format!("{} %", f(share * 100.0, 0));
        self.out.log(&format!(
            "brake zone T{}: {verdict:?} ({}% green, early {} late {}, peak -{}/+{}, bleed -{}/+{}) -> {key}",
            zone.turn,
            f(zone.score * 100.0, 0),
            metres(zone.early_metres),
            metres(zone.late_metres),
            pct(zone.peak_under),
            pct(zone.peak_over),
            pct(zone.bleed_under),
            pct(zone.bleed_over),
        ));
        Some(key)
    }
}
