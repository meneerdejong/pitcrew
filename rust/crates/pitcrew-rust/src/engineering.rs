pub(crate) mod style;
mod view;
use pitcrew_core::{
    coaching::RaceFacts,
    models::TelemetryData,
    strategy::{EngineerHistory, RacePlan, StrategySnapshot},
};
use pitcrew_services::{
    engine::CoachingEngine,
    phrases::L,
    storage::{dotnet::DateTime, LocalTelemetryStore},
};
use serde::{Deserialize, Serialize};
use std::{
    path::{Path, PathBuf},
    sync::{Arc, Mutex, MutexGuard},
};
pub(crate) use view::{session_advice, ui};

pub(crate) type Link = Arc<Mutex<Controls>>;
pub(crate) fn lock(link: &Link) -> MutexGuard<'_, Controls> {
    link.lock()
        .unwrap_or_else(std::sync::PoisonError::into_inner)
}
const PLAN: &str = "ui_carlo_plan";
const USE: &str = "ui_carlo_use_champ";
const CARD: &str = "ui_setup_test_last";
#[derive(Clone)]
struct Calendar {
    round: i32,
    track: String,
    plan: RacePlan,
}

/// Radio corrections are private to the current round. Reapply them in the
/// driver's order when a calendar update brings in new settings or a new
/// session starts on the same circuit.
#[derive(Default)]
struct SpokenPlan {
    race: String,
    season: String,
    round: i32,
    changes: Vec<RaceFacts>,
}

pub(crate) struct Controls {
    spoken: SpokenPlan,
    manual: RacePlan,
    use_calendar: bool,
    calendar: Option<Calendar>,
    here: String,
    revision: u64,
    last_test: Option<(String, String)>,
    error: Option<String>,
}
pub(crate) fn link(store: &LocalTelemetryStore) -> Link {
    let setting = |k| store.get_coach_setting(k).ok().flatten();
    let manual = setting(PLAN)
        .and_then(|v| serde_json::from_str(&v).ok())
        .unwrap_or_default();
    let last_test = setting(CARD).filter(|text| !text.is_empty()).map(|text| {
        text.split_once('\u{1f}')
            .map(|(a, b)| (a.into(), b.into()))
            .unwrap_or((text, String::new()))
    });
    Arc::new(Mutex::new(Controls {
        spoken: Default::default(),
        manual,
        use_calendar: setting(USE).is_none_or(|v| !v.eq_ignore_ascii_case("false")),
        calendar: None,
        here: String::new(),
        revision: 1,
        last_test,
        error: None,
    }))
}
impl Controls {
    fn load_calendar(&mut self, round: Option<(String, pitcrew_core::championship::SeasonRound)>) {
        self.calendar = round.and_then(|(season, round)| {
            let mut plan = round.to_race_plan()?;
            if self.spoken.race != self.here
                || self.spoken.season != season
                || self.spoken.round != round.round_number
            {
                self.spoken = SpokenPlan {
                    race: self.here.clone(),
                    season,
                    round: round.round_number,
                    changes: Vec::new(),
                };
            }
            for facts in &self.spoken.changes {
                facts.apply_to(&mut plan);
            }
            Some(Calendar {
                round: round.round_number,
                track: round.track_display(),
                plan,
            })
        });
        if self.calendar.is_none() {
            self.spoken = SpokenPlan::default();
        }
        self.revision += 1;
    }

    fn save_card(&mut self, store: &LocalTelemetryStore, test: &(String, String)) {
        if self.last_test.as_ref() == Some(test) {
            return;
        }
        match store
            .save_coach_settings_atomically(&[(CARD, &format!("{}\u{1f}{}", test.0, test.1))], true)
        {
            Ok(()) => self.last_test = Some(test.clone()),
            Err(e) => self.error = Some(e.to_string()),
        }
    }
    fn effective(&self) -> RacePlan {
        self.calendar
            .as_ref()
            .filter(|_| self.use_calendar)
            .map_or_else(|| self.manual.clone(), |c| c.plan.clone())
    }
    fn save_manual(&mut self, store: &LocalTelemetryStore, here: &str, mut plan: RacePlan) -> bool {
        if self.here != here {
            return false;
        }
        plan.source = "handmatig".into();
        plan.made_for = here.into();
        plan.made_at = DateTime::utc_now().to_o();
        self.replace(store, plan)
    }
    fn replace(&mut self, store: &LocalTelemetryStore, plan: RacePlan) -> bool {
        let res = serde_json::to_string(&plan)
            .map_err(|e| e.to_string())
            .and_then(|json| {
                store
                    .save_coach_settings_atomically(&[(PLAN, &json)], true)
                    .map_err(|e| e.to_string())
            });
        match res {
            Ok(()) => {
                self.manual = plan;
                self.revision += 1;
                self.error = None;
                true
            }
            Err(e) => {
                self.error = Some(e);
                false
            }
        }
    }
    fn set_calendar(&mut self, store: &LocalTelemetryStore, next: bool) {
        match store
            .save_coach_settings_atomically(&[(USE, if next { "True" } else { "False" })], true)
        {
            Ok(()) => {
                self.use_calendar = next;
                self.revision += 1;
                self.error = None;
            }
            Err(e) => self.error = Some(e.to_string()),
        }
    }
}
/// What Carlo's page shows of the session being driven: his strategy, his setup advice of the last stint, the setup
/// test and what he knows from earlier sessions.
#[derive(Clone, Default)]
pub(crate) struct Live {
    pub(crate) snapshot: Option<Arc<StrategySnapshot>>,
    /// CarloLiveAdviceText, worded as ShowCarloAdvice does; empty until the first advice.
    advice: Arc<String>,
    test: Option<(String, String)>,
    history: Option<Arc<EngineerHistory>>,
}
#[derive(Serialize, Deserialize)]
#[serde(default, rename_all = "PascalCase")]
struct SavedHistory {
    litres_per_lap: f32,
    fuel_multiplier: f32,
    avg_lap_time: f32,
    best_lap_time: f32,
    tyre_wear_per_lap: f32,
    tyre_multiplier: f32,
    source: String,
}
impl Default for SavedHistory {
    fn default() -> Self {
        Self {
            litres_per_lap: 0.,
            fuel_multiplier: 1.,
            avg_lap_time: 0.,
            best_lap_time: 0.,
            tyre_wear_per_lap: 0.,
            tyre_multiplier: 1.,
            source: String::new(),
        }
    }
}
impl From<&EngineerHistory> for SavedHistory {
    fn from(h: &EngineerHistory) -> Self {
        Self {
            litres_per_lap: h.litres_per_lap,
            fuel_multiplier: h.fuel_multiplier,
            avg_lap_time: h.avg_lap_time,
            best_lap_time: h.best_lap_time,
            tyre_wear_per_lap: h.tyre_wear_per_lap,
            tyre_multiplier: h.tyre_multiplier,
            source: h.source.clone(),
        }
    }
}
impl From<SavedHistory> for EngineerHistory {
    fn from(h: SavedHistory) -> Self {
        Self {
            litres_per_lap: h.litres_per_lap,
            fuel_multiplier: h.fuel_multiplier,
            avg_lap_time: h.avg_lap_time,
            best_lap_time: h.best_lap_time,
            tyre_wear_per_lap: h.tyre_wear_per_lap,
            tyre_multiplier: h.tyre_multiplier,
            source: h.source,
        }
    }
}
#[derive(Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Weekend {
    history: SavedHistory,
    saved_at: String,
}

impl Weekend {
    fn read(json: &str, now: DateTime) -> Option<EngineerHistory> {
        // WPF writes the fields beside SavedAt, Linux and Rust under History.
        let mut saved: serde_json::Value = serde_json::from_str(json).ok()?;
        let when = DateTime::try_parse_universal(saved.get("SavedAt")?.as_str()?)?;
        if !(0.0..3. * 86400.).contains(&now.seconds_since(&when)) {
            return None;
        }
        let history = saved
            .get_mut("History")
            .map(serde_json::Value::take)
            .unwrap_or(saved);
        let mut h: SavedHistory = serde_json::from_value(history).ok()?;
        if !h.litres_per_lap.is_finite() || h.litres_per_lap <= 0. {
            return None;
        }
        let local = pitcrew_services::ai::text::local_seconds(when.unix_seconds());
        let time = Self::local_label(local.floor() as i64, &L::lang());
        h.source = L::get_args("ui.carlo.source_weekend", &[time.into()]);
        Some(h.into())
    }

    /// The "ddd HH:mm" specifier in ui.carlo.source_weekend. The short day names
    /// are CultureInfo.GetCultureInfo(code) values measured with .NET 10.
    fn local_label(seconds: i64, lang: &str) -> String {
        let days = match lang {
            "nl" => ["ma", "di", "wo", "do", "vr", "za", "zo"],
            "de" => ["Mo", "Di", "Mi", "Do", "Fr", "Sa", "So"],
            "fr" => ["lun.", "mar.", "mer.", "jeu.", "ven.", "sam.", "dim."],
            "es" => ["lun", "mar", "mié", "jue", "vie", "sáb", "dom"],
            "it" => ["lun", "mar", "mer", "gio", "ven", "sab", "dom"],
            "pl" => ["pon.", "wt.", "śr.", "czw.", "pt.", "sob.", "niedz."],
            "ko" => ["월", "화", "수", "목", "금", "토", "일"],
            "ru" => ["пн", "вт", "ср", "чт", "пт", "сб", "вс"],
            "pt" => ["seg.", "ter.", "qua.", "qui.", "sex.", "sáb.", "dom."],
            "ja" => ["月", "火", "水", "木", "金", "土", "日"],
            _ => ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"],
        };
        // 1 January 1970 was a Thursday.
        let day = (seconds.div_euclid(86400) + 3).rem_euclid(7);
        let time = seconds.rem_euclid(86400);
        format!(
            "{} {:02}:{:02}",
            days[day as usize],
            time / 3600,
            time / 60 % 60
        )
    }
}

pub(crate) struct Run {
    pub controls: Link,
    pub live: Live,
    profile: PathBuf,
    key: String,
    history_key: String,
    track: String,
    variation: String,
    seen: u64,
    applied: Option<RacePlan>,
    calendar_revision: u64,
    ams2: bool,
}
impl Run {
    pub fn new(store: &LocalTelemetryStore) -> Self {
        let db = PathBuf::from(store.get_database_path());
        let profile = db
            .parent()
            .and_then(Path::parent)
            .unwrap_or_else(|| Path::new(""))
            .to_owned();
        Self {
            controls: link(store),
            live: Default::default(),
            profile,
            key: String::new(),
            history_key: String::new(),
            track: String::new(),
            variation: String::new(),
            seen: 0,
            applied: None,
            calendar_revision: 0,
            ams2: false,
        }
    }
    pub fn start(
        &mut self,
        store: &LocalTelemetryStore,
        engine: &mut CoachingEngine,
        game: &str,
        id: i32,
        frame: &TelemetryData,
    ) {
        self.live = Default::default();
        self.seen = 0;
        self.applied = None;
        self.calendar_revision = 0;
        self.ams2 = pitcrew_core::setup::setup_catalog::is_ams2(game);
        self.track.clone_from(&frame.track_name);
        self.variation.clone_from(&frame.track_variation);
        self.key = RacePlan::race_key(Some(game), Some(&self.track), Some(&self.variation));
        self.history_key = format!(
            "ui_carlo_hist|{game}|{}|{}",
            frame.track_name, frame.car_name
        );
        {
            let mut c = lock(&self.controls);
            c.here.clone_from(&self.key);
            c.calendar = None;
            if c.spoken.race != self.key {
                c.spoken = Default::default();
            }
            let (plan, changed, _) = c.manual.for_race(&self.key);
            if changed && !c.replace(store, plan.clone()) {
                c.manual = plan;
                c.revision += 1;
            }
        }
        // Older database laps lack multiplier metadata. They are assumed
        // to have been driven with today's settings (CarloSessionStarted).
        self.apply(engine);
        let plan = engine
            .engineer()
            .expect("apply sets up the engineer")
            .plan();
        let weekend = store
            .get_coach_setting(&self.history_key)
            .ok()
            .flatten()
            .and_then(|s| Weekend::read(&s, DateTime::utc_now()));
        let history = weekend.or_else(|| {
            store
                .load_carlo_history(game, &frame.track_name, &frame.car_name, id)
                .map(|h| EngineerHistory {
                    litres_per_lap: h.litres_per_lap,
                    avg_lap_time: h.avg_lap_time,
                    best_lap_time: h.best_lap_time,
                    tyre_wear_per_lap: h.tyre_wear_per_lap,
                    source: L::get_args(h.source_key, &[h.source_laps.into()]),
                    fuel_multiplier: plan.fuel_multiplier,
                    tyre_multiplier: plan.tyre_wear_multiplier,
                })
        });
        self.live.history = history.clone().map(Arc::new);
        engine.set_carlo_history(history);
    }
    pub fn apply(&mut self, engine: &mut CoachingEngine) {
        let version = crate::championship::plan_revision();
        if self.ams2 && self.calendar_revision != version && !self.key.is_empty() {
            self.calendar_revision = version;
            match crate::championship::plan_round(&self.profile, &self.track, &self.variation) {
                Ok(result) => lock(&self.controls).load_calendar(result),
                Err(e) => {
                    let mut c = lock(&self.controls);
                    c.calendar = None;
                    c.revision += 1;
                    c.error = Some(e);
                }
            }
        }
        let c = lock(&self.controls);
        if self.seen != c.revision {
            self.seen = c.revision;
            let plan = c.effective();
            if self.applied.as_ref() != Some(&plan) {
                engine.set_race_plan(&plan);
                self.applied = Some(plan);
            }
        }
    }
    pub fn change_spoken(&mut self, store: &LocalTelemetryStore, facts: &RaceFacts) {
        let mut c = lock(&self.controls);
        if c.here != self.key || !facts.any() {
            return;
        }
        if c.use_calendar {
            if let Some(calendar) = &mut c.calendar {
                facts.apply_to(&mut calendar.plan);
                c.spoken.changes.push(facts.clone());
                c.revision += 1;
                return;
            }
        }
        let mut plan = c.manual.clone();
        facts.apply_to(&mut plan);
        c.save_manual(store, &self.key, plan);
    }
    pub fn measured(&mut self, store: &LocalTelemetryStore, h: &EngineerHistory) {
        if self.history_key.is_empty()
            || self.track.is_empty()
            || !h.litres_per_lap.is_finite()
            || h.litres_per_lap <= 0.
        {
            return;
        }
        if let Ok(data) = serde_json::to_string(&Weekend {
            saved_at: DateTime::utc_now().to_o(),
            history: h.into(),
        }) {
            if let Err(e) = store.save_coach_setting(&self.history_key, &data) {
                lock(&self.controls).error = Some(e.to_string());
            }
        }
    }
    pub fn strategy(&mut self, s: StrategySnapshot) {
        self.live.snapshot = Some(Arc::new(s));
    }
    pub fn advice(&mut self, a: &pitcrew_core::setup::SetupAdvice, engine: &CoachingEngine) {
        if let Some(p) = engine.carlo_phrases() {
            self.live.advice = Arc::new(view::advice_text(a, p));
        }
    }
    pub fn observe(
        &mut self,
        store: &LocalTelemetryStore,
        engine: &CoachingEngine,
        _frame: &TelemetryData,
    ) {
        self.live.test = engine.setup_test_card();
        if engine
            .setup_test()
            .is_some_and(|t| t.state == pitcrew_core::setup::setup_test::TestState::Done)
        {
            if let Some(test) = &self.live.test {
                lock(&self.controls).save_card(store, test);
            }
        }
    }
    /// A finished lap. The C# Carlo tab has no lap list (Fred's report has the lap times), so nothing is kept.
    pub fn end(&mut self) {
        let mut controls = lock(&self.controls);
        if controls.here == self.key {
            controls.here.clear();
            controls.calendar = None;
            controls.revision += 1;
        }
        self.key.clear();
        self.history_key.clear();
        self.live = Default::default();
        self.seen = 0;
    }
}

#[cfg(test)]
mod tests;
