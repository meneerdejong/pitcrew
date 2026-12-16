//! Published garage evidence and pending driver edits are bound to one account and API origin.
use pitcrew_core::setup::{
    setup_capabilities as caps, Axle, CarSetupProfile, SetupCapabilityCar as Car,
    SetupCapabilitySource as Source, SetupCapabilityState as State, SetupParam,
};
use pitcrew_services::{
    api::{PitCrewApiClient, SetupCapabilityEdit, SetupCapabilityVote},
    engine::stand_ins::SetupCapabilityService,
    logging::AppLog,
    phrases::L,
};
use serde::{Deserialize, Serialize};
use std::{
    path::{Path, PathBuf},
    sync::{Arc, Mutex, MutexGuard},
    time::{Duration, Instant},
};
#[derive(Clone, Default, Serialize, Deserialize)]
struct Vote {
    parameter: String,
    axle: String,
    adjustable: i32,
    fixed: i32,
    mine: Option<String>,
}
impl From<SetupCapabilityVote> for Vote {
    fn from(v: SetupCapabilityVote) -> Self {
        Self {
            parameter: v.parameter.unwrap_or_default(),
            axle: v.axle.unwrap_or_default(),
            adjustable: v.adjustable,
            fixed: v.fixed,
            mine: v.mine,
        }
    }
}
#[derive(Clone, PartialEq, Eq, Serialize, Deserialize)]
struct Edit {
    param: String,
    axle: String,
    state: String,
}
#[derive(Clone, Default, Serialize, Deserialize)]
struct Data {
    game: String,
    car: String,
    class: String,
    votes: Vec<Vote>,
    pending: Vec<Edit>,
}
impl Data {
    fn car(&self) -> Option<Car> {
        Car::from(&self.game, &self.car, &self.class)
    }
}
struct Cache {
    base: PathBuf,
    key: Option<(String, i32)>,
    api: Option<Arc<PitCrewApiClient>>,
    file: Option<PathBuf>,
    cars: Vec<Data>,
    last: Option<(Car, Instant)>,
    next: Instant,
    busy: bool,
    revision: i32,
    disabled: bool,
}
impl Cache {
    fn row(&mut self, car: &Car) -> &mut Data {
        let i = self
            .cars
            .iter()
            .position(|v| v.car().as_ref() == Some(car))
            .unwrap_or_else(|| {
                self.cars.push(Data {
                    game: car.game.clone(),
                    car: car.car.clone(),
                    class: car.car_class.clone(),
                    ..Data::default()
                });
                self.cars.len() - 1
            });
        &mut self.cars[i]
    }
    fn save(&mut self) -> bool {
        let Some(p) = &self.file else { return false };
        let result = (|| {
            std::fs::create_dir_all(&self.base)?;
            let tmp = tempfile::NamedTempFile::new_in(&self.base)?;
            serde_json::to_writer(tmp.as_file(), &self.cars)?;
            tmp.persist(p).map_err(|e| e.error)?;
            Ok::<_, std::io::Error>(())
        })();
        if let Err(e) = result {
            self.disabled = true;
            AppLog::sync().append(&format!("Garage evidence: {e}\n"));
            return false;
        }
        self.revision = self.revision.wrapping_add(1);
        true
    }
}
#[derive(Clone)]
pub struct Community(Arc<Mutex<Cache>>);
impl Community {
    pub fn new(folder: &Path) -> Self {
        Self(Arc::new(Mutex::new(Cache {
            base: folder.join("SetupCapabilities"),
            key: None,
            file: None,
            api: None,
            cars: Vec::new(),
            last: None,
            next: Instant::now(),
            revision: 0,
            busy: false,
            disabled: false,
        })))
    }
    fn lock(&self) -> MutexGuard<'_, Cache> {
        self.0
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner)
    }
    pub fn bind(&self, api: Option<&Arc<PitCrewApiClient>>) {
        use sha2::{Digest, Sha256};
        let mut c = self.lock();
        let key = api.and_then(|a| a.user_id().map(|id| (a.base_url(), id)));
        c.api = api.filter(|_| key.is_some()).cloned();
        if c.key == key {
            return;
        }
        c.key = key.clone();
        c.revision = c.revision.wrapping_add(1);
        c.disabled = false;
        c.cars.clear();
        c.last = None;
        c.next = Instant::now();
        c.file = None;
        if let Some((origin, id)) = key {
            let file = c
                .base
                .join(format!("{:x}-{id}.json", Sha256::digest(origin.as_bytes())));
            match std::fs::read(&file) {
                Ok(raw) => match serde_json::from_slice(&raw) {
                    Ok(rows) => c.cars = rows,
                    Err(_) => c.disabled = true,
                },
                Err(e) if e.kind() == std::io::ErrorKind::NotFound => {}
                Err(_) => c.disabled = true,
            }
            c.file = Some(file);
        }
    }
    /// The verdict includes local evidence even when the driver hasn't signed in.
    /// Only read cached totals here; hovering must never request or submit a vote.
    pub(super) fn details(
        &self,
        profile: &CarSetupProfile,
        car: &Car,
        param: SetupParam,
        axle: Axle,
    ) -> Vec<String> {
        let evidence = caps::evidence(profile, param, axle);
        let state = L::get(&format!(
            "ui.setup.community.state_{}",
            evidence.state.name().to_ascii_lowercase()
        ));
        let source = L::get(&format!(
            "ui.setup.community.source_{}",
            evidence.source.name().to_ascii_lowercase()
        ));
        let mut lines = vec![L::get_args(
            "ui.setup.community.verdict",
            &[state.into(), source.into()],
        )];
        let c = self.lock();
        if c.disabled {
            lines.push(L::get("ui.setup.community.offline"));
        } else if c.key.is_none() {
            lines.push(L::get("ui.setup.community.sign_in"));
        } else if let Some(row) = c.cars.iter().find(|r| r.car().as_ref() == Some(car)) {
            if let Some(v) = row
                .votes
                .iter()
                .find(|v| v.parameter == param.name() && v.axle == axle.name())
            {
                lines.push(L::get_args(
                    "ui.setup.community.votes",
                    &[v.adjustable.into(), v.fixed.into()],
                ));
            }
            if row
                .pending
                .iter()
                .any(|e| e.param == param.name() && e.axle == axle.name())
            {
                lines.push(L::get("ui.setup.community.pending"));
            }
        }
        lines
    }

    fn start(&self, asked: &Car) {
        let mut c = self.lock();
        if c.busy || c.disabled || c.key.is_none() || Instant::now() < c.next {
            return;
        }
        let Some(api) = c.api.clone() else { return };
        let Some(auth) = api.capability_auth() else {
            return;
        };
        let key = (auth.base_url.clone(), auth.user);
        if c.key.as_ref() != Some(&key) {
            return;
        }
        let (car, edit) = if let Some((car, edit)) = c
            .cars
            .iter()
            .find_map(|r| Some((r.car()?, r.pending.first()?.clone())))
        {
            (car, Some(edit))
        } else {
            if c.last
                .as_ref()
                .is_some_and(|(k, at)| k == asked && at.elapsed() < Duration::from_secs(60))
            {
                return;
            }
            (asked.clone(), None)
        };
        c.last = Some((car.clone(), Instant::now()));
        c.busy = true;
        let this = self.clone();
        drop(c);
        std::thread::spawn(move || {
            let change = edit.as_ref().and_then(|e| {
                Some(SetupCapabilityEdit {
                    parameter: SetupParam::parse(&e.param, false)?,
                    axle: Axle::parse(&e.axle, false)?,
                    state: state(&e.state),
                })
            });
            let result =
                api.setup_capabilities(&auth.base_url, &auth.token, &car, change.as_ref(), None);
            let mut c = this.lock();
            c.busy = false;
            if c.key.as_ref() != Some(&key)
                || api.user_id() != Some(key.1)
                || api.base_url() != key.0
            {
                return;
            }
            let Some(answer) = result else {
                c.next = Instant::now() + Duration::from_secs(30);
                return;
            };
            let row = c.row(&car);
            if let Some(old) = edit {
                row.pending.retain(|p| p != &old);
            }
            if !answer.rejected {
                row.votes = answer.options.into_iter().map(Vote::from).collect();
            } else {
                c.last = None;
            }
            c.save();
        });
    }
}
fn state(s: &str) -> State {
    match s.to_ascii_lowercase().as_str() {
        "adjustable" => State::Adjustable,
        "fixed" => State::Fixed,
        _ => State::Unknown,
    }
}
fn opinion(v: &Vote, pending: bool) -> State {
    let mine = state(v.mine.as_deref().unwrap_or(""));
    if !pending && mine != State::Unknown {
        return State::Unknown;
    }
    let yes = i64::from(v.adjustable) - i64::from(mine == State::Adjustable);
    let no = i64::from(v.fixed) - i64::from(mine == State::Fixed);
    match yes.cmp(&no) {
        std::cmp::Ordering::Greater => State::Adjustable,
        std::cmp::Ordering::Less => State::Fixed,
        _ => State::Unknown,
    }
}
impl SetupCapabilityService for Community {
    fn is_signed_in(&self) -> bool {
        let c = self.lock();
        !c.disabled && c.key.is_some()
    }
    fn revision(&self) -> i32 {
        self.lock().revision
    }
    fn touch(&self, car: &Car) {
        self.start(car)
    }
    fn apply(&self, profile: &mut CarSetupProfile, car: &Car, own: bool) {
        let c = self.lock();
        if c.disabled {
            return;
        }
        let Some(row) = c.cars.iter().find(|r| r.car().as_ref() == Some(car)) else {
            return;
        };
        let mut settings = Vec::new();
        for v in &row.votes {
            let (Some(p), Some(axle)) = (
                SetupParam::parse(&v.parameter, false),
                Axle::parse(&v.axle, false),
            ) else {
                continue;
            };
            if !caps::axles(p).contains(&axle)
                || (!own && caps::evidence(profile, p, axle).source == Source::Game)
            {
                continue;
            }
            let edit = row
                .pending
                .iter()
                .find(|e| e.param == p.name() && e.axle == axle.name());
            let st = if own {
                edit.map(|e| state(&e.state))
                    .unwrap_or_else(|| state(v.mine.as_deref().unwrap_or("")))
            } else {
                opinion(v, edit.is_some())
            };
            settings.push(((p, axle), st));
        }
        if own {
            for e in &row.pending {
                if let (Some(p), Some(a)) = (
                    SetupParam::parse(&e.param, false),
                    Axle::parse(&e.axle, false),
                ) {
                    if caps::axles(p).contains(&a)
                        && !settings.iter().any(|(slot, _)| *slot == (p, a))
                    {
                        settings.push(((p, a), state(&e.state)));
                    }
                }
            }
        }
        caps::apply(
            profile,
            if own { Source::Own } else { Source::Community },
            &settings,
        );
    }
    fn set(&self, car: &Car, param: SetupParam, axle: Axle, st: State) {
        if !caps::axles(param).contains(&axle) {
            return;
        }
        let mut c = self.lock();
        if c.key.is_none() || c.disabled {
            return;
        }
        let row = c.row(car);
        row.pending
            .retain(|e| e.param != param.name() || e.axle != axle.name());
        row.pending.push(Edit {
            param: param.name().into(),
            axle: axle.name().into(),
            state: st.name().into(),
        });
        let saved = c.save();
        drop(c);
        if saved {
            self.start(car);
        }
    }
}
#[cfg(test)]
mod tests {
    #[test]
    fn only_a_matching_car_and_axle_show_cached_votes_and_unsent_changes() {
        use super::*;
        let root = tempfile::tempdir().unwrap();
        let service = Community::new(root.path());
        let profile = CarSetupProfile::default();
        let car = Car::from("AC", "GT", "").unwrap();
        let param = SetupParam::TyrePressure;
        {
            let mut cache = service.lock();
            cache.key = Some(("http://localhost".into(), 1));
            let row = cache.row(&car);
            row.votes.push(Vote {
                parameter: param.name().into(),
                axle: Axle::Front.name().into(),
                adjustable: 4,
                fixed: 1,
                mine: None,
            });
            row.pending.push(Edit {
                param: param.name().into(),
                axle: Axle::Front.name().into(),
                state: "Fixed".into(),
            });
        }
        let details = service.details(&profile, &car, param, Axle::Front);
        assert_eq!(
            details[1],
            L::get_args("ui.setup.community.votes", &[4.into(), 1.into()])
        );
        assert_eq!(details[2], L::get("ui.setup.community.pending"));
        assert_eq!(service.details(&profile, &car, param, Axle::Rear).len(), 1);
        assert_eq!(
            service
                .details(
                    &profile,
                    &Car::from("AC", "GT2", "").unwrap(),
                    param,
                    Axle::Front
                )
                .len(),
            1
        );
        service.bind(None);
        assert_eq!(
            service.details(&profile, &car, param, Axle::Front)[1],
            L::get("ui.setup.community.sign_in")
        );
    }

    #[test]
    fn community_opinion_does_not_count_the_drivers_own_vote() {
        use super::*;
        let v = Vote {
            adjustable: 1,
            fixed: 1,
            mine: Some("adjustable".into()),
            ..Default::default()
        };
        assert_eq!(opinion(&v, false), State::Unknown);
        assert_eq!(opinion(&v, true), State::Fixed);
    }
}
