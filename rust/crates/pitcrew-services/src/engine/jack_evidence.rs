//! The frozen reference Jack chose and the clean passes of that corner since.
//! Only the small card snapshot crosses the boundary to the desktop.
use pitcrew_core::coaching::corner_coach::FocusEvidence;
use std::sync::Arc;

#[derive(Clone, Debug)]
pub struct Card {
    pub focus: FocusEvidence,
    pub since: usize,
    pub median: Option<f32>,
}
#[derive(Default)]
pub(super) struct Evidence {
    sorted: Vec<f32>,
    current: Option<Arc<Card>>,
}
impl Evidence {
    pub(super) fn focus(&mut self, focus: FocusEvidence) {
        self.sorted.clear();
        self.current = Some(Arc::new(Card {
            focus,
            since: 0,
            median: None,
        }));
    }
    pub(super) fn measured(&mut self, turn: i32, counted: bool, valid: bool, seconds: f32) {
        let Some(card) = self.current.as_mut() else {
            return;
        };
        if !counted || !valid || turn != card.focus.turn || !seconds.is_finite() {
            return;
        }
        let idx = self.sorted.partition_point(|v| *v <= seconds);
        self.sorted.insert(idx, seconds);
        let len = self.sorted.len();
        let card = Arc::make_mut(card);
        card.since = len;
        card.median = Some(if len % 2 == 1 {
            self.sorted[len / 2]
        } else {
            (self.sorted[len / 2 - 1] + self.sorted[len / 2]) * 0.5
        });
    }
}
impl super::coaching_engine::CoachingEngine {
    pub fn jack_evidence(&self) -> Option<Arc<Card>> {
        self.jack_evidence.current.clone()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use pitcrew_core::coaching::{FindingKind, SkillRung};
    #[test]
    fn only_clean_passes_of_focused_turn_change_the_card() {
        let mut state = Evidence::default();
        let focus = FocusEvidence {
            turn: 2,
            label: 7,
            kind: FindingKind::ExitSlow,
            rung: SkillRung::Line,
            loss: 0.76,
            rival: None,
            ref_lap: 3,
            from_history: true,
            ref_seconds: 7.8,
            clean: 2,
            passes: 4,
        };
        state.focus(focus.clone());
        let before = state.current.clone().unwrap();
        for (turn, counted, valid, sec) in [
            (3, true, true, 6.0),
            (2, false, true, 5.0),
            (2, true, false, 5.0),
            (2, true, true, f32::NAN),
            (2, true, true, 9.0),
            (2, true, true, 7.0),
        ] {
            state.measured(turn, counted, valid, sec);
        }
        let card = state.current.as_ref().unwrap();
        assert_eq!((card.since, card.median), (2, Some(8.0)));
        assert_eq!(before.since, 0);
        state.measured(2, true, true, 8.5);
        assert_eq!(state.current.as_ref().unwrap().median, Some(8.5));
        state.focus(focus);
        assert_eq!(state.current.as_ref().unwrap().since, 0);
    }
}
