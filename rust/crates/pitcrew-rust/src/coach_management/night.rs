use super::data::{self, Result};
use pitcrew_services::{
    analysis::{NightProposalSet, NightProposalStore},
    phrases::L,
    storage::{dotnet::new_guid_n, LocalTelemetryStore},
};
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::Write,
    path::{Path, PathBuf},
};

/// Count visible proposals by id. Older decisions outside the fourteen displayed nights have no effect.
pub(super) fn open(set: &NightProposalSet, choices: &data::Decisions) -> usize {
    set.texts
        .iter()
        .filter(|p| !choices.contains_key(&p.id))
        .count()
}

pub(super) fn fold(set: &NightProposalSet, choices: &data::Decisions) -> String {
    L::get_args(
        "ui.coach.proposals_fold",
        &[
            (set.texts.len() as i32).into(),
            (open(set, choices) as i32).into(),
        ],
    )
}

pub(super) fn heading(set: &NightProposalSet) -> String {
    // A filename is a calendar date, not a UTC timestamp. Never shift the night across a time-zone boundary.
    let date = set.date_label(|year, month, day| match L::culture().name {
        "nl" => format!("{day:02}-{month:02}-{year:04}"),
        "de" | "pl" | "ru" => format!("{day:02}.{month:02}.{year:04}"),
        "ja" => format!("{year:04}/{month:02}/{day:02}"),
        "ko" => format!("{year:04}. {month}. {day}."),
        _ => format!("{day:02}/{month:02}/{year:04}"),
    });
    L::get_args("ui.coach.proposals_night", &[date.into()])
}

pub fn read(profile: &Path) -> (PathBuf, Vec<NightProposalSet>) {
    read_from(profile, &NightProposalStore::default_folder())
}
pub(super) fn read_from(profile: &Path, official: &Path) -> (PathBuf, Vec<NightProposalSet>) {
    let own = NightProposalStore::new(Some(&profile.join("Night")));
    let official = NightProposalStore::new(Some(official));
    let mut list = std::collections::BTreeMap::new();
    for night in official.all().into_iter().chain(own.all()) {
        list.insert(night.date.clone(), night);
    }
    (
        official.proposals_folder(),
        list.into_values()
            .rev()
            .take(NightProposalStore::NIGHTS)
            .collect(),
    )
}
const ID: &str = "ui_night_export_id";
const HASH: &str = "ui_night_export_hash";
const PENDING: &str = "ui_night_export_pending";
pub fn id(store: &LocalTelemetryStore) -> String {
    store
        .get_coach_setting(ID)
        .ok()
        .flatten()
        .unwrap_or_default()
}
fn own_dir(path: &Path) -> Result<()> {
    if let Err(e) = fs::create_dir(path) {
        if e.kind() != std::io::ErrorKind::AlreadyExists {
            return Err(e.to_string());
        }
    }
    let metadata = fs::symlink_metadata(path).map_err(|e| e.to_string())?;
    if !metadata.is_dir() || linked(&metadata) {
        return Err(path.display().to_string());
    }
    Ok(())
}
fn linked(meta: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        meta.file_attributes() & 0x400 != 0
    }
    #[cfg(not(windows))]
    {
        meta.file_type().is_symlink()
    }
}
pub fn export(profile: &Path, store: &LocalTelemetryStore) -> Result<()> {
    let value = |k| {
        store
            .get_coach_setting(k)
            .map(|v| v.unwrap_or_default())
            .map_err(|e| e.to_string())
    };
    let mut id = value(ID)?;
    if id.is_empty() {
        id = new_guid_n();
        store
            .save_coach_settings_atomically(&[(ID, &id)], true)
            .map_err(|e| e.to_string())?;
    }
    if id.len() != 32
        || !id
            .bytes()
            .all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c))
    {
        return Err(id);
    }
    let mut folder = profile.to_owned();
    for dir in ["Night", "proposals", "decisions"] {
        folder.push(dir);
        own_dir(&folder)?;
    }
    let path = folder.join(format!("{id}.json"));
    let previous = value(HASH)?;
    let pending = value(PENDING)?;
    let hash = |v: &[u8]| format!("{:X}", Sha256::digest(v));
    match fs::symlink_metadata(&path) {
        Ok(m) if m.is_file() && !linked(&m) => {
            let actual = hash(&fs::read(&path).map_err(|e| e.to_string())?);
            if actual != previous && actual != pending {
                return Err(path.display().to_string());
            }
        }
        Err(e) if e.kind() == std::io::ErrorKind::NotFound && previous.is_empty() => (),
        _ => return Err(path.display().to_string()),
    }
    let report: std::collections::BTreeMap<_, _> = data::decisions(store)?
        .into_iter()
        .map(|(id, d)| (id, serde_json::json!({"status":d.status,"when":d.when})))
        .collect();
    let bytes = serde_json::to_vec_pretty(&report).expect("strings");
    let next = hash(&bytes);
    store
        .save_coach_settings_atomically(&[(PENDING, &next)], true)
        .map_err(|e| e.to_string())?;
    let mut temporary = tempfile::NamedTempFile::new_in(&folder).map_err(|e| e.to_string())?;
    temporary
        .write_all(&bytes)
        .and_then(|_| temporary.as_file().sync_all())
        .map_err(|e| e.to_string())?;
    temporary.persist(&path).map_err(|e| e.to_string())?;
    #[cfg(unix)]
    {
        fs::File::open(&folder)
            .and_then(|f| f.sync_all())
            .map_err(|e| e.to_string())?;
    }
    store
        .save_coach_settings_atomically(&[(HASH, &next), (PENDING, ""), (data::DIRTY, "")], true)
        .map_err(|e| e.to_string())
}
