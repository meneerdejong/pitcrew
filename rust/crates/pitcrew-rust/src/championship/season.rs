//! Local championships use the C# season and career JSON formats. A new
//! snapshot is complete before its directory becomes the active championship.
use super::capture::Classification;
use pitcrew_core::championship::{
    career, json, livery_database::LiveryCatalogue, season_store, seed_data,
    track_database::TrackCatalogue, vehicle_classes, xml_service, CareerPlanProblem, CareerState,
    ChampionshipEngine, DotNetRandom, RoundTrackSource, SeasonRound, SeasonState, VehicleClass,
};
use pitcrew_services::{phrases::L, storage::dotnet::new_guid_n};
use std::{
    fs,
    io::{self, Write},
    path::Path,
    sync::{
        atomic::{AtomicU64, Ordering},
        LazyLock,
    },
};
use tempfile::NamedTempFile;

pub(super) static TRACKS: LazyLock<TrackCatalogue> = LazyLock::new(|| {
    TrackCatalogue::parse(include_str!(
        "../../../../../PitCrew.Core/Championship/Data/ams2_tracks.psv"
    ))
});
pub(super) static LIVERIES: LazyLock<LiveryCatalogue> = LazyLock::new(|| {
    LiveryCatalogue::parse(include_str!(
        "../../../../../PitCrew.Core/Championship/Data/ams2_liveries.psv"
    ))
});

static EDITS: AtomicU64 = AtomicU64::new(1);

pub(super) fn revision() -> u64 {
    EDITS.load(Ordering::Acquire)
}

fn lock(root: &Path) -> Result<fs::File, String> {
    fs::create_dir_all(root).map_err(|e| e.to_string())?;
    let file = fs::OpenOptions::new()
        .create(true)
        .truncate(false)
        .read(true)
        .write(true)
        .open(root.join("season.lock"))
        .map_err(|e| e.to_string())?;
    file.lock().map_err(|e| e.to_string())?;
    Ok(file)
}

fn optional_text(path: &Path) -> Result<Option<String>, String> {
    match fs::read_to_string(path) {
        Ok(value) => Ok(Some(value)),
        Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
        Err(e) => Err(e.to_string()),
    }
}

#[derive(Clone)]
pub(super) struct Snapshot {
    pub active: bool,
    pub pending: Option<Classification>,
    pub ignored_sessions: Vec<i32>,
    pub captured_sessions:Vec<i32>,
    pub state: SeasonState,
    pub career: Option<CareerState>,
}

impl Snapshot {
    pub fn from_files(file: &Path) -> Result<Self, String> {
        let state = season_store::load(file).map_err(|e| e.to_string())?;
        if state.vehicle_class_name.is_empty() || state.drivers.is_empty() {
            return Err(L::get("ui.champ.generate_first"));
        }
        let career_file = file.with_file_name("career.json");
        let career = match fs::read_to_string(career_file) {
            Ok(raw) => Some(json::from_str::<CareerState>(&raw).map_err(|e| e.to_string())?),
            Err(e) if e.kind() == io::ErrorKind::NotFound => None,
            Err(e) => return Err(e.to_string()),
        };
        let active = optional_text(&file.with_file_name("desktop-championship-active.json"))?
            .map(|s| json::from_str::<bool>(&s))
            .transpose()
            .map_err(|e| e.to_string())?
            .unwrap_or(true);
        let pending = optional_text(&file.with_file_name("championship-pending-result.json"))?
            .map(|s| json::from_str::<Classification>(&s))
            .transpose()
            .map_err(|e| e.to_string())?
            .filter(|result| {
                result.season_id == state.season_id
                    && result.round > 0
                    && !state
                        .calendar
                        .iter()
                        .any(|r| r.round_number == result.round && r.completed)
            });
        let ignored_sessions = optional_text(&file.with_file_name("ignored-sessions.json"))?
            .map(|s| json::from_str::<Vec<i32>>(&s))
            .transpose()
            .map_err(|e| e.to_string())?
            .unwrap_or_default();
        let captured_sessions=optional_text(&file.with_file_name("captured-sessions.json"))?.map(|s|json::from_str::<Vec<i32>>(&s)).transpose().map_err(|e|e.to_string())?.unwrap_or_default();
        let mut snapshot = Self {
            state,
            career,
            active,
            pending,
            ignored_sessions,captured_sessions,
        };
        let engine = snapshot.engine();
        if let Some(career) = snapshot.career.as_mut().filter(|c| {
            c.active
                && !c.completed
                && c.current_season_id == snapshot.state.season_id
                && !c.current_season_id.is_empty()
                && engine.is_finished()
        }) {
            career::close_season(career, &engine);
        }
        Ok(snapshot)
    }

    pub fn engine(&self) -> ChampionshipEngine {
        let state = &self.state;
        let mut engine = ChampionshipEngine::restore(
            &state.vehicle_class_name,
            state.current_round,
            &state.drivers,
            Some(state.calendar.clone()),
            Some(state.feed.clone()),
            Some(state.player.clone()),
            None,
        );
        engine.fixed_level = state.fixed_level;
        engine
    }

    fn from_engine(
        engine: &ChampionshipEngine,
        id: String,
        level: i32,
        career: Option<CareerState>,
    ) -> Self {
        Self {
            active: career
                .as_ref()
                .is_some_and(|c| c.active && c.current_season_id == id),
            pending: None,
            ignored_sessions: Vec::new(),captured_sessions:Vec::new(),
            state: SeasonState {
                season_id: id,
                vehicle_class_name: engine.vehicle_class_name().to_owned(),
                current_round: engine.current_round(),
                drivers: engine.drivers().to_vec(),
                calendar: engine.calendar.clone(),
                player: engine.player.clone(),
                fixed_level: engine.fixed_level,
                difficulty_level: level,
                ..Default::default()
            },
            career,
        }
    }

    pub fn generate(
        class: VehicleClass,
        count: usize,
        level: i32,
        calendar: Vec<SeasonRound>,
        lang: &str,
        prior: Option<CareerState>,
    ) -> Self {
        let mut rng = DotNetRandom::from_clock();
        let roster =
            ChampionshipEngine::generate_field(Some(lang), count.clamp(1, 30), level, &mut rng);
        let mut engine = ChampionshipEngine::new(class.file_name, &roster, Some(rng));
        engine.calendar = calendar;
        Self::from_engine(&engine, new_guid_n(), level, prior)
    }

    pub fn career_season(prev: Option<&Self>, lang: &str) -> Result<Self, String> {
        let mut career = prev
            .and_then(|s| s.career.clone())
            .filter(|c| c.active && !c.completed)
            .unwrap_or_else(|| CareerState {
                active: true,
                ..CareerState::default()
            });
        if let Some(season) = prev {
            if !career.current_season_id.is_empty()
                && career.current_season_id == season.state.season_id
                && !season.engine().is_finished()
            {
                return Err(L::get("ui.career.season_running"));
            }
        }
        let mut rng = DotNetRandom::from_clock();
        let plan = career::plan_season(
            &career,
            &|name| LIVERIES.get_liveries(name).len() as i32,
            TRACKS.all(),
            seed_data::get_initial_drivers(Some(lang)).len() as i32,
            &mut rng,
        )
        .map_err(|why| match why {
            CareerPlanProblem::NoClass => {
                let step = career.step.clamp(0, career::ladder().len() as i32 - 1) as usize;
                L::get_args(
                    "ui.career.no_class",
                    &[L::get(&format!("ui.career.step.{}", career::ladder()[step].key)).into()],
                )
            }
            _ => L::get("ui.champ.no_tracks"),
        })?;
        let roster = ChampionshipEngine::generate_field(
            Some(lang),
            plan.field_size as usize,
            plan.level,
            &mut rng,
        );
        let mut engine = ChampionshipEngine::new(plan.class.file_name, &roster, Some(rng));
        engine.calendar = plan
            .calendar
            .iter()
            .enumerate()
            .map(|(i, track)| {
                let mut r = SeasonRound::new(i as i32 + 1, &track.key, RoundTrackSource::Chosen);
                r.set_laps(10);
                r
            })
            .collect();
        let id = new_guid_n();
        career::begin_season(
            &mut career,
            &mut engine,
            &id,
            plan.class.file_name,
            plan.level,
        );
        Ok(Self::from_engine(&engine, id, plan.level, Some(career)))
    }

    pub fn export(&self, folder: &Path) -> Result<String, String> {
        let class = vehicle_classes::find_by_file_name(&self.state.vehicle_class_name)
            .ok_or_else(|| L::get_args("ui.champ.class_not_in_catalogue", &[self.state.vehicle_class_name.as_str().into()]))?;
        let liveries = LIVERIES.get_liveries(class.file_name);
        if liveries.is_empty() {
            return Err(L::get_args(
                "ui.champ.export_no_liveries",
                &[class.display_name.into()],
            ));
        }
        let (drivers, dropped) = self
            .engine()
            .build_game_field(self.state.difficulty_level, liveries);
        let xml = xml_service::export_to_string(&drivers).map_err(|e| e.to_string())?;
        let path = folder.join(format!("{}.xml", class.file_name));
        let backup = folder.join(format!("{}.xml.pitcrew.bak", class.file_name));
        if path.exists() && !backup.exists() {
            let mut original = fs::File::open(&path).map_err(|e| e.to_string())?;
            let mut copy = NamedTempFile::new_in(folder).map_err(|e| e.to_string())?;
            io::copy(&mut original, &mut copy).map_err(|e| e.to_string())?;
            if let Err(e) = copy.persist_noclobber(&backup) {
                if e.error.kind() != io::ErrorKind::AlreadyExists {
                    return Err(e.error.to_string());
                }
            }
        }
        replace_file(&path, xml.as_bytes()).map_err(|e| e.to_string())?;
        let dest = path.display().to_string();
        Ok(if dropped > 0 {
            L::get_args(
                "ui.champ.exported_dropped",
                &[
                    drivers.len().into(),
                    dest.into(),
                    dropped.into(),
                    class.display_name.into(),
                    liveries.len().into(),
                ],
            )
        } else {
            L::get_args("ui.champ.exported", &[drivers.len().into(), dest.into()])
        })
    }

    pub fn activate(&self, root: &Path) -> Result<(), String> {
        let _lock = lock(root)?;
        self.publish(root)
    }

    /// The finish, its outbox entry and any career promotion must become visible together.
    pub fn edit(
        root: &Path,
        id: &str,
        change: impl FnOnce(&mut Self) -> Result<bool, String>,
    ) -> Result<bool, String> {
        let _lock = lock(root)?;
        let Some(mut snapshot) = Self::current(root)? else {
            return Ok(false);
        };
        if snapshot.state.season_id != id || !change(&mut snapshot)? {
            return Ok(false);
        }
        snapshot.publish(root)?;
        Ok(true)
    }

    fn publish(&self, root: &Path) -> Result<(), String> {
        let stage = tempfile::Builder::new()
            .prefix("season-")
            .tempdir_in(root)
            .map_err(|e| e.to_string())?;
        season_store::save(&stage.path().join("championship.json"), &self.state)
            .map_err(|e| e.to_string())?;
        if let Some(career) = &self.career {
            career
                .save(&stage.path().join("career.json"))
                .map_err(|e| e.to_string())?;
        }
        fs::write(
            stage.path().join("desktop-championship-active.json"),
            json::to_string(&self.active),
        )
        .map_err(|e| e.to_string())?;
        if let Some(result) = &self.pending {
            fs::write(
                stage.path().join("championship-pending-result.json"),
                json::to_string(result),
            )
            .map_err(|e| e.to_string())?;
        }
        if !self.captured_sessions.is_empty() {
            fs::write(stage.path().join("captured-sessions.json"),json::to_string(&self.captured_sessions)).map_err(|e|e.to_string())?;
        }
        if !self.ignored_sessions.is_empty() {
            fs::write(
                stage.path().join("ignored-sessions.json"),
                json::to_string(&self.ignored_sessions),
            )
            .map_err(|e| e.to_string())?;
        }
        let name = stage
            .path()
            .file_name()
            .unwrap()
            .to_string_lossy()
            .to_string();
        replace_file(&root.join("current"), name.as_bytes()).map_err(|e| e.to_string())?;
        let _directory = stage.keep();
        EDITS.fetch_add(1, Ordering::Release);
        Ok(())
    }

    pub fn update_calendar(&mut self, root: &Path, draft: &[SeasonRound]) -> Result<(), String> {
        let _lock = lock(root)?;
        let path = current_path(root).map_err(|e| e.to_string())?;
        if path
            .with_file_name("championship-pending-result.json")
            .try_exists()
            .map_err(|e| e.to_string())?
        {
            return Err(io::Error::from(io::ErrorKind::WouldBlock).to_string());
        }
        let mut disk = season_store::load(&path).map_err(|e| e.to_string())?;
        if disk.season_id != self.state.season_id || disk.calendar != self.state.calendar {
            return Err(io::Error::from(io::ErrorKind::WouldBlock).to_string());
        }
        let mut updated = draft.to_vec();
        for finished in disk.calendar.iter().filter(|round| round.completed) {
            if let Some(slot) = updated
                .iter_mut()
                .find(|r| r.round_number == finished.round_number)
            {
                *slot = finished.clone();
            } else {
                updated.push(finished.clone());
            }
        }
        updated.sort_by_key(|round| round.round_number);
        disk.calendar = updated;
        replace_file(&path, json::to_string_indented(&disk).as_bytes())
            .map_err(|e| e.to_string())?;
        self.state = disk;
        EDITS.fetch_add(1, Ordering::Release);
        Ok(())
    }

    pub fn current(root: &Path) -> Result<Option<Self>, String> {
        match current_path(root) {
            Ok(path) => Self::from_files(&path).map(Some),
            Err(e) if e.kind() == io::ErrorKind::NotFound => Ok(None),
            Err(e) => Err(e.to_string()),
        }
    }
}

pub(super) fn current_path(root: &Path) -> io::Result<std::path::PathBuf> {
    let name = fs::read_to_string(root.join("current"))?;
    if !name.starts_with("season-") || !name.bytes().all(|c| c.is_ascii_alphanumeric() || c == b'-')
    {
        return Err(io::Error::from(io::ErrorKind::InvalidData));
    }
    Ok(root.join(name).join("championship.json"))
}

pub(super) fn replace_file(path: &Path, bytes: &[u8]) -> io::Result<()> {
    let parent = path
        .parent()
        .ok_or_else(|| io::Error::from(io::ErrorKind::InvalidInput))?;
    let mut tmp = NamedTempFile::new_in(parent)?;
    tmp.write_all(bytes)?;
    tmp.as_file_mut().sync_all()?;
    tmp.persist(path)?;
    Ok(())
}

pub(super) fn shuffled_calendar(rounds: usize, rng: &mut DotNetRandom) -> Vec<SeasonRound> {
    let mut tracks: Vec<_> = TRACKS.all().iter().collect();
    for i in (1..tracks.len()).rev() {
        tracks.swap(i, rng.next_max(i as i32 + 1) as usize);
    }
    tracks
        .into_iter()
        .take(rounds)
        .enumerate()
        .map(|(n, t)| {
            let mut round = SeasonRound::new(n as i32 + 1, &t.key, RoundTrackSource::Random);
            round.set_laps(10);
            round
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn editing_upcoming_rounds_keeps_completed_rounds_and_the_source_profile() {
        let csharp = tempfile::tempdir().unwrap();
        let profile = tempfile::tempdir().unwrap();
        let path = csharp.path().join("championship.json");
        let roster = vehicle_classes::find_by_file_name("GT3_Gen2").unwrap();
        let mut sample = Snapshot::generate(
            *roster,
            10,
            5,
            shuffled_calendar(3, &mut DotNetRandom::new(1)),
            "en",
            None,
        );
        sample.state.calendar[0].completed = true;
        season_store::save(&path, &sample.state).unwrap();
        let before = fs::read(&path).unwrap();
        let mut local = Snapshot::from_files(&path).unwrap();
        local.activate(profile.path()).unwrap();
        let mut changed = local.state.calendar.clone();
        changed[0].set_laps(100);
        changed[1].set_laps(16);
        local.update_calendar(profile.path(), &changed).unwrap();
        assert_eq!(local.state.calendar[0], sample.state.calendar[0]);
        assert_eq!(
            Snapshot::current(profile.path())
                .unwrap()
                .unwrap()
                .state
                .calendar[1]
                .laps(),
            16
        );
        assert_eq!(fs::read(path).unwrap(), before);
    }

    #[test]
    fn generated_field_survives_reload_and_exports_the_csharp_game_format() {
        let dir = tempfile::tempdir().unwrap();
        let roster = vehicle_classes::find_by_file_name("GT3_Gen2").unwrap();
        let calendar = shuffled_calendar(3, &mut DotNetRandom::new(1));
        let s = Snapshot::generate(*roster, 10, 5, calendar, "nl", None);
        s.activate(dir.path()).unwrap();
        let back = Snapshot::current(dir.path()).unwrap().unwrap();
        assert_eq!(s.state, back.state);
        let xml = dir.path().join("GT3_Gen2.xml");
        fs::write(&xml, "original").unwrap();
        back.export(dir.path()).unwrap();
        assert_eq!(xml_service::import(&xml).unwrap().len(), 10);
        assert_eq!(
            fs::read_to_string(dir.path().join("GT3_Gen2.xml.pitcrew.bak")).unwrap(),
            "original"
        );
        let s2 = Snapshot::career_season(Some(&back), "nl").unwrap();
        assert!(s2.career.as_ref().unwrap().active);
        assert_eq!(s2.state.fixed_level, Some(s2.state.difficulty_level));
        assert_eq!(
            s2.career.as_ref().unwrap().current_season_id,
            s2.state.season_id
        );
        s2.activate(dir.path()).unwrap();
        let back = Snapshot::current(dir.path()).unwrap().unwrap();
        assert_eq!(back.career, s2.career);
        assert!(Snapshot::career_season(Some(&back), "nl").is_err());
    }
}
