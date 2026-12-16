//! Port of `TrackLimits/Ams2TrackGeometryService.cs`.
//!
//! The C# reads the archive with `PaintBooth.Ams2Pak` and `PakKeys`, which are not ported: [`TrackArchives`] is what
//! the service uses of them (and of the file system). The checks the C# makes on the archive file itself (its
//! envelope, the member bounds, the hash before and after) belong to whoever implements [`TrackArchives::read`].
//! The background `Task` is a thread; a cancelled load is one whose generation is no longer the service's.

use std::path::{Path, PathBuf};
use std::sync::{Arc, Mutex, MutexGuard};

use pitcrew_core::championship::dotnet::eq_ignore_case;
use pitcrew_core::models::{GameState, TelemetryData, Vec3};

use super::ams2_track_geometry::Ams2TrackGeometry;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum GeometryLoadStatus {
    Idle,
    Loading,
    Ready,
    ReadyWithAnomalies,
    GameNotFound,
    KeysMissing,
    LayoutNotFound,
    AmbiguousLayout,
    InvalidData,
    Failed,
    Disposed,
}

/// Why an archive could not be read.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ArchiveError {
    /// `InvalidDataException`, with its message.
    InvalidData(String),
    /// `PaintBoothException`, with its code ("KEYS_MISSING", ...).
    PaintBooth(String),
    /// Any other exception, with the name of its type.
    Other(String),
}

/// The AIW and GCL of one track archive, and the SHA-256 of the archive file (lower-case hex).
pub struct ArchiveMembers {
    pub aiw: Vec<u8>,
    pub gcl: Vec<u8>,
    pub archive_sha256: String,
}

/// What the service uses of the game's files (`Ams2Library.FindAms2Dir`, `PakKeys.Ready`, `Ams2Pak`).
pub trait TrackArchives: Send + Sync {
    /// The game's folder, or `None` when it is not installed.
    fn find_install(&self) -> Option<PathBuf>;
    /// Every file under `Pakfiles/TRACKS` of the install; `None` when that folder is not there.
    fn track_files(&self, install: &Path) -> Option<Vec<PathBuf>>;
    /// `PakKeys.Ready`.
    fn keys_ready(&self) -> bool;
    /// The one AIW and the one GCL of the archive, checked as the C# checks them.
    fn read(&self, archive: &Path) -> Result<ArchiveMembers, ArchiveError>;
}

#[derive(Clone)]
struct Snapshot {
    identity: String,
    status: GeometryLoadStatus,
    detail: String,
    geometry: Option<Arc<Ams2TrackGeometry>>,
}

impl Snapshot {
    fn new(identity: &str, status: GeometryLoadStatus, detail: &str) -> Snapshot {
        Snapshot {
            identity: identity.to_string(),
            status,
            detail: detail.to_string(),
            geometry: None,
        }
    }
}

struct Inner {
    /// At most four tracks, the oldest first.
    cache: Vec<Snapshot>,
    snapshot: Snapshot,
    generation: i32,
    disposed: bool,
}

/// Only the background loader touches files. Identity changes cannot publish a previous track's result.
pub struct Ams2TrackGeometryService {
    archives: Arc<dyn TrackArchives>,
    inner: Arc<Mutex<Inner>>,
    /// One load at a time (`_loadGate`).
    load_gate: Arc<Mutex<()>>,
}

fn lock<T>(mutex: &Mutex<T>) -> MutexGuard<'_, T> {
    mutex.lock().unwrap_or_else(|poisoned| poisoned.into_inner())
}

fn file_name(path: &Path) -> String {
    path.file_name()
        .map(|name| name.to_string_lossy().into_owned())
        .unwrap_or_default()
}

impl Ams2TrackGeometryService {
    pub fn new(archives: Arc<dyn TrackArchives>) -> Self {
        Ams2TrackGeometryService {
            archives,
            inner: Arc::new(Mutex::new(Inner {
                cache: Vec::new(),
                snapshot: Snapshot::new("", GeometryLoadStatus::Idle, ""),
                generation: 0,
                disposed: false,
            })),
            load_gate: Arc::new(Mutex::new(())),
        }
    }

    pub fn status(&self) -> GeometryLoadStatus {
        lock(&self.inner).snapshot.status
    }

    pub fn status_detail(&self) -> String {
        lock(&self.inner).snapshot.detail.clone()
    }

    pub fn enrich(&self, data: &mut TelemetryData) {
        if data.track_limits.is_none() {
            return;
        }
        let (track, layout) = (data.track_name.clone(), data.track_variation.clone());
        let id = format!("{track}\0{layout}");
        let snapshot = {
            let mut inner = lock(&self.inner);
            if inner.disposed {
                return;
            }
            if !eq_ignore_case(&inner.snapshot.identity, &id) {
                inner.generation += 1;
                let generation = inner.generation;
                match inner
                    .cache
                    .iter()
                    .find(|cached| eq_ignore_case(&cached.identity, &id))
                    .cloned()
                {
                    Some(cached) => inner.snapshot = cached,
                    None => {
                        inner.snapshot =
                            Snapshot::new(&id, GeometryLoadStatus::Loading, "Loading local AIW/GCL");
                        let (archives, shared, gate) =
                            (self.archives.clone(), self.inner.clone(), self.load_gate.clone());
                        let id = id.clone();
                        std::thread::spawn(move || {
                            load_in_background(&*archives, &shared, &gate, &track, &layout, &id, generation)
                        });
                    }
                }
            }
            inner.snapshot.clone()
        };
        let (game_state, viewing_other_car, pose) =
            (data.game_state, data.viewing_other_car, data.world_position);
        let Some(limits) = data.track_limits.as_deref_mut() else {
            return;
        };
        limits.geometry_source.clear();
        limits.geometry_kind.clear();
        limits.ai_left_m = None;
        limits.ai_right_m = None;
        limits.geometry_left_m = None;
        limits.geometry_right_m = None;
        limits.geometry_lateral_m = None;
        limits.geometry_flag = None;
        limits.channels.retain(|key, _| {
            !(key.starts_with("ams2.gcl.")
                || key.starts_with("ams2.aiw.")
                || key.starts_with("ams2.geometry."))
        });
        let Some(geometry) = snapshot.geometry else {
            return;
        };
        if game_state != GameState::IngamePlaying
            || viewing_other_car
            || !pose.iter().all(|x| x.is_finite() && x.abs() < 10_000_000.0)
        {
            return;
        }
        let Some(observation) = geometry.query(Vec3::new(pose[0], pose[1], pose[2])) else {
            return;
        };
        limits.geometry_source = geometry.source().to_string();
        limits.geometry_kind = if geometry.has_ai_corridor() && geometry.has_cut_mesh() {
            "AMS2.AIW-XYZ+GCL.reference-XZ"
        } else if geometry.has_cut_mesh() {
            "AMS2.GCL.reference-XZ"
        } else {
            "AMS2.AIW-XYZ.corridor"
        }
        .to_string();
        limits.ai_left_m = observation.ai_left_m;
        limits.ai_right_m = observation.ai_right_m;
        limits.geometry_left_m = observation.ai_left_m;
        limits.geometry_right_m = observation.ai_right_m;
        limits.geometry_lateral_m = observation.lateral_m;
        limits.geometry_flag = match observation.flags.as_deref() {
            Some([flag]) => i32::try_from(*flag).ok(),
            _ => None,
        };
        let mut channel = |name: &str, value: Option<f64>| {
            if let Some(value) = value {
                limits.channels.insert(name.to_string(), value);
            }
        };
        channel(
            "ams2.gcl.reference_match_count",
            observation.triangle_matches.map(f64::from),
        );
        for flag in observation.flags.iter().flatten() {
            channel(&format!("ams2.gcl.flag.{flag}"), Some(1.0));
        }
        channel("ams2.gcl.reference_height_delta_min_m", observation.minimum_height_delta_m);
        channel("ams2.gcl.reference_height_delta_max_m", observation.maximum_height_delta_m);
        channel("ams2.aiw.horizontal_distance_m", observation.ai_distance_m);
        channel("ams2.aiw.nearest_xyz_distance_m", observation.ai_3d_distance_m);
        channel("ams2.aiw.nearest_xz_distance_m", observation.ai_xz_only_distance_m);
        channel("ams2.aiw.selected_xyz_height_delta_m", observation.ai_height_delta_m);
        channel("ams2.aiw.xz_only_height_delta_m", observation.ai_xz_only_height_delta_m);
        channel("ams2.aiw.second_xyz_segment_distance_m", observation.ai_second_3d_distance_m);
        channel(
            "ams2.aiw.xyz_vs_xz_segment_differs",
            observation
                .ai_projection_segment_differs
                .map(|differs| if differs { 1.0 } else { 0.0 }),
        );
        channel("ams2.geometry.anomaly_count", Some(geometry.anomalies().len() as f64));
    }

    /// Exact name first; only hyphen/underscore substitutions are allowed as a unique fallback.
    pub fn match_archive_names(files: &[PathBuf], candidate: &str) -> Vec<PathBuf> {
        let expected = format!("{candidate}_Physics.bff");
        let exact: Vec<PathBuf> = files
            .iter()
            .filter(|p| eq_ignore_case(&file_name(p), &expected))
            .take(2)
            .cloned()
            .collect();
        if !exact.is_empty() {
            return exact;
        }
        let normalize = |value: &str| value.replace('-', "_");
        files
            .iter()
            .filter(|p| eq_ignore_case(&normalize(&file_name(p)), &normalize(&expected)))
            .take(2)
            .cloned()
            .collect()
    }

    pub fn clear_cache(&self) {
        let mut inner = lock(&self.inner);
        if inner.disposed {
            return;
        }
        inner.generation += 1;
        inner.cache.clear();
        inner.snapshot = Snapshot::new("", GeometryLoadStatus::Idle, "");
    }

    pub fn dispose(&self) {
        let mut inner = lock(&self.inner);
        if inner.disposed {
            return;
        }
        inner.disposed = true;
        inner.generation += 1;
        inner.cache.clear();
        inner.snapshot = Snapshot::new("", GeometryLoadStatus::Disposed, "");
    }
}

impl Drop for Ams2TrackGeometryService {
    fn drop(&mut self) {
        self.dispose();
    }
}

fn load_in_background(
    archives: &dyn TrackArchives,
    shared: &Mutex<Inner>,
    gate: &Mutex<()>,
    track: &str,
    layout: &str,
    id: &str,
    generation: i32,
) {
    let cancelled = || {
        let inner = lock(shared);
        inner.disposed || inner.generation != generation
    };
    let result = {
        let _one_at_a_time = lock(gate);
        if cancelled() {
            return;
        }
        match load(archives, track, layout, id, &cancelled) {
            Ok(Some(snapshot)) => snapshot,
            Ok(None) => return,
            Err(ArchiveError::InvalidData(message)) => {
                Snapshot::new(id, GeometryLoadStatus::InvalidData, &message)
            }
            Err(ArchiveError::PaintBooth(code)) => Snapshot::new(
                id,
                if code == "KEYS_MISSING" {
                    GeometryLoadStatus::KeysMissing
                } else {
                    GeometryLoadStatus::Failed
                },
                &code,
            ),
            // A corrupt local key/archive must complete the worker with a status, never strand the UI in Loading.
            Err(ArchiveError::Other(kind)) => Snapshot::new(id, GeometryLoadStatus::Failed, &kind),
        }
    };
    let mut inner = lock(shared);
    if inner.disposed || inner.generation != generation {
        return;
    }
    if result.geometry.is_some() {
        if inner.cache.len() >= 4 {
            inner.cache.remove(0);
        }
        match inner
            .cache
            .iter_mut()
            .find(|cached| eq_ignore_case(&cached.identity, id))
        {
            Some(cached) => *cached = result.clone(),
            None => inner.cache.push(result.clone()),
        }
    }
    inner.snapshot = result;
}

/// `Ok(None)`: cancelled.
fn load(
    archives: &dyn TrackArchives,
    track: &str,
    layout: &str,
    id: &str,
    cancelled: &dyn Fn() -> bool,
) -> Result<Option<Snapshot>, ArchiveError> {
    let candidate = if layout.is_empty() { track } else { layout };
    // (`Path.GetInvalidFileNameChars` on Windows; on Linux the C# only refuses a NUL and a slash)
    let invalid = |c: char| {
        if cfg!(windows) {
            c < ' ' || matches!(c, '"' | '<' | '>' | '|' | ':' | '*' | '?' | '\\' | '/')
        } else {
            c == '\0' || c == '/'
        }
    };
    if candidate.trim().is_empty()
        || candidate.chars().any(invalid)
        || candidate.contains('/')
        || candidate.contains('\\')
        || candidate == "."
        || candidate == ".."
    {
        return Ok(Some(Snapshot::new(
            id,
            GeometryLoadStatus::LayoutNotFound,
            "No exact local layout identifier",
        )));
    }
    let files = archives
        .find_install()
        .and_then(|root| archives.track_files(&root));
    let Some(files) = files else {
        return Ok(Some(Snapshot::new(
            id,
            GeometryLoadStatus::GameNotFound,
            "AMS2 track directory unavailable",
        )));
    };
    let name = format!("{candidate}_Physics.bff");
    let files: Vec<PathBuf> = files
        .into_iter()
        .filter(|p| {
            pitcrew_core::championship::dotnet::ends_with_ignore_case(&p.to_string_lossy(), "_Physics.bff")
        })
        .collect();
    let matches = Ams2TrackGeometryService::match_archive_names(&files, candidate);
    if matches.len() != 1 {
        return Ok(Some(Snapshot::new(
            id,
            if matches.is_empty() {
                GeometryLoadStatus::LayoutNotFound
            } else {
                GeometryLoadStatus::AmbiguousLayout
            },
            &format!("Archive name: {name}"),
        )));
    }
    if !archives.keys_ready() {
        return Ok(Some(Snapshot::new(
            id,
            GeometryLoadStatus::KeysMissing,
            "KEYS_MISSING",
        )));
    }
    if cancelled() {
        return Ok(None);
    }
    let file = &matches[0];
    let members = archives.read(file)?;
    if cancelled() {
        return Ok(None);
    }
    let geometry = Ams2TrackGeometry::parse(
        &members.aiw,
        &members.gcl,
        &format!(
            "AMS2.local:{};archive-sha256={}",
            file_name(file),
            members.archive_sha256
        ),
    )
    .map_err(ArchiveError::InvalidData)?;
    if cancelled() {
        return Ok(None);
    }
    let anomalies = geometry.anomalies();
    Ok(Some(Snapshot {
        identity: id.to_string(),
        status: if anomalies.is_empty() {
            GeometryLoadStatus::Ready
        } else {
            GeometryLoadStatus::ReadyWithAnomalies
        },
        detail: anomalies.join("; "),
        geometry: Some(Arc::new(geometry)),
    }))
}
