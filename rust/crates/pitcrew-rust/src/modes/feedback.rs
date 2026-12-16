//! Transient, per-run feedback for the HUD. A frozen telemetry stream must not
//! leave an impact, split, or score on screen indefinitely.
use pitcrew_core::{
    destruction::{StuntEvent, StuntEventKind},
    drift::{DriftEvent, DriftEventKind, DriftScorer},
    rally::{CarCondition, ConditionArea, RallyEvent, RallyEventKind, RallyStageStats},
};
use pitcrew_services::phrases::{
    dotnet::{f32_to_string, f64_to_string},
    L,
};
use std::time::{Duration, Instant};

pub(super) fn number(value: f32, format: &str) -> String {
    if !value.is_finite() {
        return "—".into();
    }
    f32_to_string(value, format, L::culture()).unwrap_or_default()
}

pub(super) fn points(value: f32) -> String {
    number(value, "N0")
}

pub(super) fn record(total: f64, previous: f64) -> Option<String> {
    (previous > 0. && total > previous).then(|| {
        let n = |value| f64_to_string(value, "N0", L::culture()).unwrap_or_default();
        L::get_args(
            "ui.destruction.new_best",
            &[n(total).into(), n(previous).into()],
        )
    })
}

pub(super) fn stage_time(seconds: f32) -> String {
    // The timer is invariant, including in languages that use a decimal comma.
    let tenths = if seconds.is_finite() {
        (seconds.max(0.) * 10.).round() as u64
    } else {
        0
    };
    format!("{}:{:02}.{}", tenths / 600, tenths / 10 % 60, tenths % 10)
}

pub(super) fn delta(seconds: f32) -> String {
    if !seconds.is_finite() {
        return String::new();
    }
    format!(
        "{}{:.2}",
        if seconds >= 0. { "+" } else { "−" },
        seconds.abs()
    )
}

pub(super) fn stage_done(s: &RallyStageStats) -> String {
    let mut line = L::get_args(
        "ui.rally.stage_done",
        &[
            stage_time(s.time).into(),
            number(s.distance / 1000., "0.0").into(),
            number(s.average_speed_kmh, "0").into(),
            s.hits.into(),
        ],
    );
    if s.delta_to_best.is_finite() {
        line.push(' ');
        let key = if s.delta_to_best < 0. {
            "ui.rally.new_best"
        } else {
            "ui.rally.to_best"
        };
        line.push_str(&L::get_args(key, &[delta(s.delta_to_best).into()]));
    }
    line
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Tone {
    Success,
    Loss,
    Warning,
    Bonus,
}
use Tone::*;

pub(super) fn condition(state: CarCondition, area: ConditionArea) -> (String, Tone) {
    let (key, tone) = match state {
        CarCondition::Good => return (L::get("ui.rally.condition_ok"), Success),
        CarCondition::Damaged => ("ui.rally.condition_damaged", Warning),
        CarCondition::Critical => ("ui.rally.condition_critical", Loss),
    };
    let part = L::get(match area {
        ConditionArea::None => "ui.rally.area_none",
        ConditionArea::Body => "ui.rally.area_body",
        ConditionArea::Suspension => "ui.rally.area_suspension",
        ConditionArea::Tyre => "ui.rally.area_tyre",
        ConditionArea::Wheel => "ui.rally.area_wheel",
        ConditionArea::Engine => "ui.rally.area_engine",
    });
    (L::get_args(key, &[part.into()]), tone)
}

fn part(text: &Option<String>) -> String {
    text.as_ref()
        .filter(|s| !s.is_empty())
        .cloned()
        .unwrap_or_else(|| L::get("ui.drift.part"))
}

#[derive(Debug, Clone, Default)]
pub(super) struct Feedback {
    notice: Option<(String, Tone, Instant)>,
    pub chain: Option<(f32, Tone, Instant)>,
    pub effect: Option<(Tone, Instant)>,
}

impl Feedback {
    pub fn notice(&self, now: Instant) -> Option<(&str, Tone)> {
        let (text, tone, end) = self.notice.as_ref()?;
        (now < *end).then_some((text.as_str(), *tone))
    }

    pub fn drift(&mut self, e: &DriftEvent, now: Instant) {
        use DriftEventKind::*;
        let tone = match e.kind {
            ChainBanked | NewBestChain | Tandem | Full360 => Success,
            ChainLostSpin | ChainLostHit | ChainLostCrash => Loss,
            NearMiss => Warning,
            PartLost => Bonus,
            Contact if e.value > 0. => Success,
            _ => return,
        };
        self.chain = Some((e.points, tone, now + Duration::from_millis(1200)));
        self.effect = Some((tone, now));
        let text = match e.kind {
            PartLost => L::get_args(
                "ui.drift.part_lost",
                &[
                    part(&e.text).into(),
                    points(DriftScorer::PART_LOST_POINTS * e.multiplier * e.value).into(),
                ],
            ),
            Contact => L::get_args("ui.drift.clean_touch", &[points(e.value).into()]),
            ChainLostCrash => L::get("ui.drift.crash"),
            _ => return,
        };
        self.notice = Some((text, tone, now + Duration::from_secs(3)));
    }

    pub fn stunt(&mut self, e: &StuntEvent, now: Instant) {
        use StuntEventKind::*;
        let score = points(e.points);
        let scored = |key| L::get_args(key, &[score.as_str().into()]);
        let (text, tone) = match e.kind {
            ComboBanked => (scored("ui.stunt.combo_banked"), Success),
            NewBestCombo => (scored("ui.stunt.new_best_combo"), Success),
            ComboLost => (scored("ui.stunt.combo_lost"), Loss),
            CrashLanding => (L::get("ui.stunt.crash_landing"), Loss),
            Rollover => (scored("ui.stunt.rollover"), Warning),
            PartLost => (
                L::get_args("ui.stunt.part_lost", &[part(&e.text).into(), score.into()]),
                Warning,
            ),
            Crush => (scored("ui.stunt.crush"), Warning),
            Wreck => (scored("ui.stunt.wreck"), Loss),
            kind => {
                let key = format!("ui.stunt.{kind:?}").to_ascii_lowercase();
                let name = L::get(&key);
                let trick = match kind {
                    Backflip | Frontflip | BarrelRoll | AirSpin if e.value >= 2. => {
                        format!("{name} ×{:.0}", e.value)
                    }
                    Jump | BigAir | Wheelie | NoseWheelie | TwoWheels => {
                        format!("{name} {} s", number(e.value, "0.0"))
                    }
                    _ => name,
                };
                (format!("{trick}  +{score}"), Bonus)
            }
        };
        self.effect = Some((tone, now));
        self.notice = Some((text, tone, now + Duration::from_millis(2500)));
    }

    pub fn rally(
        &mut self,
        e: &RallyEvent,
        state: CarCondition,
        area: ConditionArea,
        now: Instant,
    ) {
        use RallyEventKind::*;
        let (text, tone) = match e.kind {
            StageStarted | StageAbandoned => {
                *self = Self::default();
                return;
            }
            Split if e.delta.is_finite() => (
                L::get_args(
                    "ui.rally.split",
                    &[number(e.value, "0").into(), delta(e.delta).into()],
                ),
                if e.delta <= 0. { Success } else { Loss },
            ),
            Hit => (
                L::get_args("ui.rally.hit", &[number(e.value, "0").into()]),
                Warning,
            ),
            ConditionWorse => condition(state, area),
            _ => return,
        };
        self.notice = Some((text, tone, now + Duration::from_secs(3)));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rally_uses_hundredths_named_damage_and_finite_direction_colours() {
        assert_eq!(stage_time(83.4), "1:23.4");
        assert_eq!(stage_time(59.99), "1:00.0");
        assert_eq!(stage_time(f32::NAN), "0:00.0");
        assert_eq!(delta(0.01), "+0.01");
        assert_eq!(delta(-0.02), "−0.02");
        assert_eq!(delta(f32::NAN), "");
        let now = Instant::now();
        let mut f = Feedback::default();
        let mut e = RallyEvent {
            kind: RallyEventKind::Split,
            time: 51.,
            value: 1.,
            delta: -0.02,
            sector_delta: 0.,
        };
        f.rally(&e, CarCondition::Good, ConditionArea::None, now);
        assert_eq!(f.notice(now).unwrap().1, Success);
        e.kind = RallyEventKind::ConditionWorse;
        f.rally(&e, CarCondition::Critical, ConditionArea::Engine, now);
        let label = L::get_args(
            "ui.rally.condition_critical",
            &[L::get("ui.rally.area_engine").into()],
        );
        assert_eq!(f.notice(now), Some((label.as_str(), Loss)));
        assert!(f.notice(now + Duration::from_secs(3)).is_none());
        e.kind = RallyEventKind::StageStarted;
        f.rally(&e, CarCondition::Good, ConditionArea::None, now);
        assert!(f.notice(now).is_none());
    }

    #[test]
    fn drift_crashes_and_stunt_bonuses_expire_without_more_frames() {
        let now = Instant::now();
        let mut f = Feedback::default();
        f.drift(
            &DriftEvent {
                kind: DriftEventKind::ChainLostCrash,
                points: 1650.,
                multiplier: 2.,
                value: 0.,
                text: None,
            },
            now,
        );
        assert_eq!(
            f.chain,
            Some((1650., Loss, now + Duration::from_millis(1200)))
        );
        assert_eq!(f.notice(now).unwrap().1, Loss);
        assert!(f.notice(now + Duration::from_secs(3)).is_none());
        f.stunt(
            &StuntEvent {
                kind: StuntEventKind::Backflip,
                points: 600.,
                multiplier: 1.,
                value: 2.,
                text: None,
            },
            now,
        );
        let (text, tone) = f.notice(now).unwrap();
        assert_eq!(tone, Bonus);
        assert!(text.contains("×2") && text.contains("+600"));
        assert!(f.notice(now + Duration::from_millis(2500)).is_none());
        assert!(record(1500., 0.).is_none());
        assert!(record(1500., 1500.).is_none());
        assert!(record(1501., 1500.).is_some());
    }
}
