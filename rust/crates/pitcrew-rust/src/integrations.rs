//! First installs and unknown bundles stay manual. Recognised, unmodified
//! older PitCrew links can be refreshed while the game is closed.
mod auto;
mod originals;
mod discovery;
pub(crate) mod waiting;
pub(crate) use discovery::beam_folders;
mod links;
mod rally;

use crate::account::look;
use eframe::egui;
use pitcrew_core::shared_memory::{
    AcSharedMemoryReader, BeamNgUdpReader, DirtRally2UdpReader, RbrUdpReader,
};
use pitcrew_services::phrases::L;
use std::{
    fs,
    io::{self, Write},
    path::{Path, PathBuf},
    sync::mpsc,
    time::Duration,
};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Game {
    Beam,
    Ac,
    Dirt,
    Rbr,
}
const GAMES: [Game; 4] = [Game::Beam, Game::Ac, Game::Dirt, Game::Rbr];
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum State {
    Missing,
    NoCsp,
    Off,
    Outdated,
    WrongFormat,
    Ready,
}
struct Info {
    state: State,
    paths: Vec<PathBuf>,
    port: u16,
}

impl Game {
    fn code(self) -> &'static str {
        match self {
            Self::Beam => "BNG",
            Self::Ac => "AC",
            Self::Dirt => "DR2",
            Self::Rbr => "RBR",
        }
    }
    fn name(self) -> &'static str {
        match self {
            Self::Beam => "BeamNG.drive",
            Self::Ac => "Assetto Corsa",
            Self::Dirt => "DiRT Rally 2.0",
            Self::Rbr => "Richard Burns Rally",
        }
    }
    fn button(self) -> &'static str {
        match self {
            Self::Beam => "ui.beamng.install_button",
            Self::Ac => "ui.ac.install_button",
            Self::Dirt => "ui.rally.enable_dr2",
            Self::Rbr => "ui.rally.enable_rbr",
        }
    }
    fn running(self) -> bool {
        match self {
            Self::Beam => BeamNgUdpReader::is_game_process_running(),
            Self::Ac => AcSharedMemoryReader::is_game_process_running(),
            Self::Dirt => DirtRally2UdpReader::is_game_process_running(),
            Self::Rbr => RbrUdpReader::is_game_process_running(),
        }
    }
    fn status(self, s: State) -> &'static str {
        match (self, s) {
            (Self::Beam, State::Missing) => "ui.beamng.status_not_found",
            (Self::Beam, State::Ready) => "ui.beamng.status_installed",
            (Self::Beam, State::Outdated) => "ui.beamng.status_outdated",
            (Self::Beam, _) => "ui.beamng.status_not_installed",
            (Self::Ac, State::Missing) => "ui.ac.status_not_found",
            (Self::Ac, State::NoCsp) => "ui.ac.status_no_csp",
            (Self::Ac, State::Ready) => "ui.ac.status_installed",
            (Self::Ac, State::Outdated) => "ui.ac.status_outdated",
            (Self::Ac, _) => "ui.ac.status_not_installed",
            (Self::Dirt, State::Ready) => "ui.rally.dr2_ready",
            (Self::Dirt, State::Missing) => "ui.rally.dr2_not_found",
            (Self::Dirt, State::WrongFormat) => "ui.rally.dr2_wrong_format",
            (Self::Dirt, _) => "ui.rally.dr2_off",
            (Self::Rbr, State::Ready) => "ui.rally.rbr_ready",
            (Self::Rbr, State::Missing) => "ui.rally.rbr_not_found",
            (Self::Rbr, _) => "ui.rally.rbr_off",
        }
    }
}

fn atomic(path: &Path, bytes: &[u8]) -> io::Result<()> {
    let mut temp =
        tempfile::NamedTempFile::new_in(path.parent().ok_or_else(|| io::Error::other("path"))?)?;
    temp.write_all(bytes)?;
    if let Ok(meta) = fs::metadata(path) {
        temp.as_file().set_permissions(meta.permissions())?;
    }
    temp.as_file().sync_all()?;
    temp.persist(path).map_err(|e| e.error)?;
    Ok(())
}

fn setting(game: Game) -> String {
    format!("game-folder-{}", game.code())
}
fn chosen(root: &Path, game: Game) -> Option<PathBuf> {
    let s = fs::read_to_string(root.join(setting(game))).ok()?;
    let p = PathBuf::from(s);
    (p.is_absolute() && p.is_dir()).then_some(p)
}

pub fn dirt_port(root: &Path) -> u16 {
    discovery::port(root)
}

fn apply(game: Game, info: &Info, running: bool) -> Result<(), String> {
    if running {
        return Err(L::get_args(
            "ui.rally.close_game_first",
            &[game.name().into()],
        ));
    }
    if matches!(info.state, State::Missing | State::NoCsp) {
        return Err(L::get(game.status(info.state)));
    }
    let path = info
        .paths
        .first()
        .ok_or_else(|| L::get(game.status(State::Missing)))?;
    match game {
        Game::Ac => links::install_ac(path),
        Game::Beam => links::install_beam(&info.paths),
        Game::Dirt => rally::enable_dirt(path),
        Game::Rbr => rally::enable_rbr(path),
    }
    .map_err(|e| L::get_args("ui.rally.enable_failed", &[e.to_string().into()]))
}

#[derive(Clone, Copy)]
enum Request {
    Scan,
    Pick(Game),
    Install(Game),
}

// A working rally configuration has no Enable button. Remember an explicitly
// chosen folder even when telemetry is already enabled on a custom UDP port.
fn remember(root: &Path, game: Game, info: &Info, selected: Option<&Path>) -> Result<Option<u16>, String> {
    if let Some(path) = selected {
        crate::resources::save_setting(root, &setting(game),
            path.to_str().ok_or_else(|| path.display().to_string())?)
            .map_err(|e| e.to_string())?;
    }
    Ok((game == Game::Dirt).then_some(info.port))
}

struct Update {
    rows: Vec<(Game, Info)>,
    result: Option<Result<String, String>>,
    port: Option<u16>,
}
#[derive(Default)]
pub struct Integrations {
    automatic: auto::Checks,
    scan_due: bool,
    root: Option<PathBuf>,
    rows: Vec<(Game, Info)>,
    pending: Option<mpsc::Receiver<Update>>,
    selected: [Option<PathBuf>; 4],
    message: Option<String>,
}

impl Integrations {
    pub fn check_links(&mut self, root: &Path, idle: bool) -> Vec<String> {
        let allowed = idle && self.pending.is_none() && std::env::var_os("PITCREW_OFFLINE").is_none();
        let notices = self.automatic.tick(root, allowed);
        // The settings pane may be closed. Starting a scan now would leave a
        // reply waiting there and prevent checks for the other game.
        self.scan_due |= !notices.is_empty();
        notices
    }

    fn refresh(&mut self, root: &Path, request: Request) {
        let picks = self.selected.clone();
        let root = root.to_owned();
        let (send, receive) = mpsc::channel();
        self.pending = Some(receive);
        std::thread::spawn(move || {
            let mut port = None;
            let mut result = None;
            if let Request::Install(game) = request {
                result = Some((|| {
                    let selected = picks[game as usize].as_deref();
                    let info = discovery::detect(game, selected);
                    apply(game, &info, game.running())?;
                    port = remember(&root, game, &info, selected)?;
                    let text = match game {
                        Game::Beam | Game::Ac => {
                            let key = if game == Game::Beam {
                                "ui.beamng.installed"
                            } else {
                                "ui.ac.installed"
                            };
                            let folders = info
                                .paths
                                .iter()
                                .map(|p| p.display().to_string())
                                .collect::<Vec<_>>()
                                .join(", ");
                            L::get_args(key, &[folders.into()])
                        }
                        Game::Dirt => L::get("ui.rally.dr2_enabled"),
                        Game::Rbr => L::get("ui.rally.rbr_enabled"),
                    };
                    Ok(text)
                })());
            }
            let rows = GAMES.into_iter().map(|game| {
                let folder = picks[game as usize].as_deref();
                let info = discovery::detect(game, folder);
                if matches!(request, Request::Pick(picked) if picked == game) && info.state == State::Ready {
                    match remember(&root, game, &info, folder) {
                        Ok(next) => port = next,
                        Err(e) => result = Some(Err(e)),
                    }
                }
                (game, info)
            }).collect();
            let _ = send.send(Update { rows, result, port });
        });
    }

    pub fn ui(&mut self, ui: &mut egui::Ui, root: &Path) -> Option<u16> {
        if self.root.as_deref() != Some(root) {
            self.root = Some(root.into());
            self.selected = GAMES.map(|g| chosen(root, g));
            self.message = None;
            self.scan_due = true;
        }
        if self.scan_due && self.pending.is_none() {
            self.scan_due = false;
            self.refresh(root, Request::Scan);
        }
        let mut port = None;
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok(update) => {
                    self.rows = update.rows;
                    if let Some(result) = update.result {
                        self.message = Some(result.unwrap_or_else(|e| e));
                    }
                    port = update.port;
                    self.pending = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.pending = None;
                    self.message = Some(L::get("ui.relationship.action_failed"));
                }
                _ => {}
            }
        }
        // The C# Games column: BeamNG, Assetto Corsa (and EVO), then the rally games, each with its status and button.
        let mut request = None;
        ui.add_enabled_ui(self.pending.is_none() && !self.automatic.busy(), |ui| {
            for game in GAMES {
                match game {
                    Game::Beam => look::sub(ui, 0., L::get("x.beamng_drive")),
                    Game::Ac => look::sub(ui, 12., "ASSETTO CORSA"),
                    Game::Dirt => look::sub(ui, 12., L::get("ui.rally.games_header")),
                    Game::Rbr => ui.add_space(8.),
                }
                if let Some((_, info)) = self.rows.iter().find(|(g, _)| *g == game) {
                    let rally = matches!(game, Game::Dirt | Game::Rbr);
                    let status = L::get_args(game.status(info.state), &[i32::from(info.port).into()]);
                    let folders = info.paths.iter().map(|p| p.display().to_string()).collect::<Vec<_>>().join("\n");
                    let show = |ui: &mut egui::Ui| {
                        let r = look::text(ui, status.clone(), 10., 0x80);
                        if !folders.is_empty() {
                            r.on_hover_text(folders.clone());
                        }
                    };
                    if rally {
                        show(ui);
                        ui.add_space(4.);
                    }
                    ui.horizontal_wrapped(|ui| {
                        // The rally buttons only show while the game's telemetry is off (EnableDr2Button, EnableRbrButton).
                        if !rally || !matches!(info.state, State::Ready | State::Missing) {
                            let key = match (game, info.state) {
                                (Game::Beam, State::Outdated) => "ui.beamng.update_button",
                                (Game::Ac, State::Outdated) => "ui.ac.update_button",
                                _ => game.button(),
                            };
                            if ui
                                .add_enabled_ui(!matches!(info.state, State::Missing | State::NoCsp), |ui| {
                                    look::button(ui, L::get(key), look::white(0x40), egui::Color32::WHITE)
                                })
                                .inner
                                .clicked()
                            {
                                request = Some(Request::Install(game));
                            }
                        }
                        // PitCrew RUST: a game folder PitCrew does not find by itself.
                        if look::link(ui, L::get("ui.linux.choose_folder"), 10., look::white(0x60)).clicked() {
                            if let Some(path) = rfd::FileDialog::new().pick_folder() {
                                self.selected[game as usize] = Some(path);
                                self.message = None;
                                request = Some(Request::Pick(game));
                            }
                        }
                    });
                    if !rally {
                        ui.add_space(4.);
                        show(ui);
                    }
                }
                match game {
                    Game::Ac => {
                        ui.add_space(8.);
                        look::text(ui, L::get("ui.ac.evo_ready"), 10., 0x80);
                    }
                    Game::Rbr => {
                        ui.add_space(8.);
                        look::text(ui, L::get("ui.rally.acr_ready"), 10., 0x80);
                    }
                    _ => {}
                }
            }
            ui.add_space(6.);
            if look::link(ui, format!("🔄 {}", L::get("x.refresh")), 10., look::TEAL).clicked() {
                request = Some(Request::Scan);
            }
        });
        if let Some(action) = request {
            self.refresh(root, action);
        }
        if self.pending.is_some() {
            ui.spinner();
            ui.ctx().request_repaint_after(Duration::from_millis(100));
        }
        if let Some(msg) = &self.message {
            look::text(ui, msg, 10., 0xCC);
        }
        port
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn original_csp_scripts_and_icon_can_be_installed_and_repaired() {
        let temp = tempfile::tempdir().unwrap();
        let base = temp.path();
        fs::write(base.join("acs.exe"), []).unwrap();
        let scan = || discovery::detect(Game::Ac, Some(base));
        assert_eq!(scan().state, State::NoCsp);
        assert!(apply(Game::Ac, &scan(), false).is_err());
        assert!(!base.join("apps").exists());
        fs::create_dir_all(base.join("extension/lua")).unwrap();
        assert_eq!(scan().state, State::Off);
        assert!(apply(Game::Ac, &scan(), true).is_err());
        assert!(!base.join("apps").exists());
        apply(Game::Ac, &scan(), false).unwrap();
        assert_eq!(scan().state, State::Ready);
        let app = base.join("apps/lua/pitcrew");
        assert!(fs::read(app.join("icon.png"))
            .unwrap()
            .starts_with(b"\x89PNG"));
        fs::write(app.join("pitcrew.lua"), "old").unwrap();
        assert_eq!(scan().state, State::Outdated);
        apply(Game::Ac, &scan(), false).unwrap();
        assert_eq!(scan().state, State::Ready);
    }
    #[test]
    fn beam_zip_contains_all_four_original_protocol_and_scenario_files() {
        let temp = tempfile::tempdir().unwrap();
        let current = temp.path().join("current");
        fs::create_dir(&current).unwrap();
        let scan = || discovery::detect(Game::Beam, Some(temp.path()));
        assert_eq!(scan().state, State::Off);
        assert!(!current.join("mods").exists());
        apply(Game::Beam, &scan(), false).unwrap();
        let zip = current.join("mods/pitcrew.zip");
        let archive = zip::ZipArchive::new(fs::File::open(&zip).unwrap()).unwrap();
        assert_eq!(archive.len(), 4);
        for name in [
            "lua/vehicle/protocols/pitcrew.lua",
            "lua/vehicle/extensions/pitcrewDriftAi.lua",
            "lua/ge/extensions/pitcrewGame.lua",
            "scripts/pitcrew/modScript.lua",
        ] {
            assert!(archive.file_names().any(|e| e == name));
        }
        assert_eq!(scan().state, State::Ready);
        drop(archive);
        fs::write(zip, b"incomplete old archive").unwrap();
        assert_eq!(scan().state, State::Outdated);
        apply(Game::Beam, &scan(), false).unwrap();
        assert_eq!(
            discovery::detect(Game::Beam, Some(&current.join("mods"))).state,
            State::Ready
        );
    }
    #[test]
    fn dirt_preserves_selected_port_other_xml_and_first_backup() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join(rally::DR_FILE);
        let original=b"<?xml version='1.0'?><hardware><!--keep--><motion_platform><udp enabled='true' extradata='1' id='a&gt;b' port='23001'/></motion_platform><udp enabled='false'/></hardware>";
        fs::write(&path, original).unwrap();
        let scan = || discovery::detect(Game::Dirt, Some(dir.path()));
        assert_eq!((scan().state, scan().port), (State::WrongFormat, 23001));
        let backup = dir.path().join("hardware_settings_config.xml.pitcrew.bak");
        assert!(!backup.exists());
        apply(Game::Dirt, &scan(), false).unwrap();
        assert_eq!((scan().state, scan().port), (State::Ready, 23001));
        let text = fs::read_to_string(&path).unwrap();
        for keep in [
            "<!--keep-->",
            "id='a&gt;b'",
            "port='23001'",
            "<udp enabled='false'/>",
            "extradata='3'",
        ] {
            assert!(text.contains(keep));
        }
        apply(Game::Dirt, &scan(), false).unwrap();
        assert_eq!(fs::read(backup).unwrap(), original);
        assert_eq!(fs::read_to_string(path).unwrap(), text);
    }
    #[test]
    fn saved_game_folder_reopens_the_udp_reader_on_the_configured_port() {
        let config = tempfile::tempdir().unwrap();
        let profile = tempfile::tempdir().unwrap();
        fs::write(config.path().join(rally::DR_FILE),"<hardware><motion_platform><udp port='30001' enabled='true' extradata='3'/></motion_platform></hardware>").unwrap();
        let info = discovery::detect(Game::Dirt, Some(config.path()));
        assert_eq!(info.state, State::Ready);
        let port = remember(profile.path(), Game::Dirt, &info, Some(config.path())).unwrap();
        assert_eq!(port, Some(30001));
        assert_eq!(fs::read_dir(config.path()).unwrap().count(), 1);
        assert_eq!(dirt_port(profile.path()), 30001);
    }
    #[test]
    fn dirt_inserts_missing_elements_and_retains_utf16_encoding() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join(rally::DR_FILE);
        for content in [
            "<hardware/>",
            "<?xml version='1.0' encoding='utf-16'?><hardware><motion_platform /></hardware>",
        ] {
            let mut raw = vec![0xff, 0xfe];
            for w in content.encode_utf16() {
                raw.extend(w.to_le_bytes());
            }
            fs::write(&path, raw).unwrap();
            rally::enable_dirt(&path).unwrap();
            assert!(fs::read(&path).unwrap().starts_with(&[0xff, 0xfe]));
            assert_eq!(rally::dirt(&path), (State::Ready, 20777));
        }
    }
    #[test]
    fn rbr_extends_only_ngp_and_preserves_latin1_crlf_and_other_tools() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join(rally::RBR_FILE);
        let original=b"; caf\xe9\r\n[NGP]\r\nudpTelemetry = 0\r\nudpTelemetryEndpoints=127.0.0.1:6776\r\n[Another]\r\nudpTelemetry=0\r\n";
        fs::write(&path, original).unwrap();
        let scan = || discovery::detect(Game::Rbr, Some(dir.path()));
        assert_eq!(scan().state, State::Off);
        apply(Game::Rbr, &scan(), false).unwrap();
        assert_eq!(scan().state, State::Ready);
        let updated = fs::read(&path).unwrap();
        assert!(updated.starts_with(b"; caf\xe9\r\n"));
        assert!(updated.ends_with(b"[Another]\r\nudpTelemetry=0\r\n"));
        assert!(String::from_utf8_lossy(&updated).contains("127.0.0.1:6776,127.0.0.1:6777\r\n"));
        apply(Game::Rbr, &scan(), false).unwrap();
        assert_eq!(fs::read(&path).unwrap(), updated);
        assert_eq!(
            fs::read(dir.path().join("RichardBurnsRally.ini.pitcrew.bak")).unwrap(),
            original
        );
        fs::write(&path, b"[Other]\n").unwrap();
        assert!(apply(Game::Rbr, &scan(), false).is_err());
        assert_eq!(fs::read(&path).unwrap(), b"[Other]\n");
    }
}
