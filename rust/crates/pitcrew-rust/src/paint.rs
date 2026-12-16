//! Browse the player's livery libraries and run the bundled PaintBooth editor in the dashboard or a browser.
//! Each profile can install and restore liveries for a car it selected on this computer.
use eframe::egui;
use pitcrew_services::game_server::paint_booth::{
    ac_library::AcLibrary, ams2_library::Ams2Library, host::PaintBoothHost, CarEntry, PbResult,
};
use crate::championship::look::{self, white};
use pitcrew_services::phrases::L;
mod server;
pub(crate) mod embedded;
pub(crate) use server::close_viewer;
mod car_model;
pub(crate) use car_model::car_model;
mod game_ams2;
mod game_bng;
mod game_editor;
pub(crate) use game_editor::PaintProject;
mod workspace;
mod game_files;
mod game_install;
mod shared;
pub(crate) use shared::{view as view_shared, SharedLivery};

use server::Painter;
use std::{sync::mpsc, thread, time::Duration};

fn paint_root() -> Result<std::path::PathBuf, String> {
    Ok(crate::resources::data_root()?.join("PaintBooth"))
}

#[derive(Clone, Copy, PartialEq, Default)]
enum Game {
    #[default]
    Assetto,
    Ams2,
    BeamNg,
    Lmu,
}

impl Game {
    fn catalog(
        self,
        host: PaintBoothHost,
        folder: Option<String>,
    ) -> PbResult<(String, Vec<CarEntry>)> {
        match self {
            Self::Assetto => {
                let library = AcLibrary::new(host);
                let root = match folder {
                    Some(path) => library.set_ac_dir(&path)?,
                    None => library.find_ac_dir().unwrap_or_default(),
                };
                let cars = if root.is_empty() {
                    Vec::new()
                } else {
                    library.list_cars(&root)?
                };
                Ok((root, cars))
            }
            Self::BeamNg | Self::Lmu => {
                let (env_name, dirfile, steam, sub) = if self == Self::BeamNg {
                    (
                        "BNG_DIR",
                        "bng.dir.txt",
                        r"steamapps\common\BeamNG.drive",
                        "content/vehicles",
                    )
                } else {
                    (
                        "LMU_DIR",
                        "lmu.dir.txt",
                        r"steamapps\common\Le Mans Ultimate",
                        "Support/LiveryTemplates",
                    )
                };
                let saved = std::path::Path::new(&host.root).join(dirfile);
                let explicit = folder.is_some();
                let candidates = if let Some(f) = folder {
                    vec![std::path::PathBuf::from(f)]
                } else {
                    std::env::var_os(env_name)
                        .map(std::path::PathBuf::from)
                        .into_iter()
                        .chain(
                            std::fs::read_to_string(&saved)
                                .ok()
                                .map(|s| std::path::PathBuf::from(s.trim())),
                        )
                        .chain(pitcrew_core::install::steam_library::game_folders(steam))
                        .collect()
                };
                let Some(path) = candidates.into_iter().find(|p| p.join(sub).is_dir()) else {
                    if explicit {
                        return Err(pitcrew_services::game_server::paint_booth::PbError {
                            code: "NO_GAME",
                            message: sub.into(),
                        });
                    }
                    return Ok((String::new(), vec![]));
                };
                let text = path.to_string_lossy().to_string();
                if explicit {
                    game_files::atomic(&saved, text.as_bytes()).map_err(|message| {
                        pitcrew_services::game_server::paint_booth::PbError {
                            code: "IO",
                            message,
                        }
                    })?;
                }
                let cars = if self == Self::BeamNg {
                    game_bng::cars(&path)
                } else {
                    game_install::lmu_cars(&path)
                }
                .map_err(|message| {
                    pitcrew_services::game_server::paint_booth::PbError {
                        code: "FORMAT",
                        message,
                    }
                })?;
                Ok((text, cars))
            }
            Self::Ams2 => {
                let library = Ams2Library::new(host);
                let root = match folder {
                    Some(path) => library.set_ams2_dir(&path)?,
                    None => library.find_ams2_dir().unwrap_or_default(),
                };
                let cars = if root.is_empty() {
                    Vec::new()
                } else {
                    library.list_cars(&root)?
                };
                Ok((root, cars))
            }
        }
    }
}

enum Work {
    Catalog(String, Vec<CarEntry>),
    Overrides(Vec<String>),
    Paint(String),
    Showroom(String),
    GameEditor(game_editor::Editor),
    Restored,
}

pub(crate) struct PaintDraft {
    pub game: String,
    pub car_id: String,
    pub file: tempfile::NamedTempFile,
}

#[derive(Default)]
pub struct PaintPage {
    pub(crate) detached: bool,
    review: bool,
    profile: Option<std::path::PathBuf>,
    game: Game,
    folder: String,
    catalog_folder: String,
    cars: Vec<CarEntry>,
    selected: Option<usize>,
    overrides: Vec<String>,
    search: String,
    initialized: bool,
    worker: Option<mpsc::Receiver<Result<Work, String>>>,
    // The catalog can be browsed without tearing down the current document.
    show_library: bool,
    browser_request: bool,
    surface: embedded::Surface,
    showroom: Option<workspace::Showroom>,
    preview: Option<String>,
    editor: Option<game_editor::Editor>,
    beam_user: Option<std::path::PathBuf>,
    error: Option<String>,
}

impl PaintPage {
    pub fn for_profile(profile: std::path::PathBuf, signed_in: bool) -> Self {
        Self {
            review: signed_in,
            profile: Some(profile),
            ..Self::default()
        }
    }
    pub(crate) fn take_draft(&self) -> Option<PaintDraft> {
        self.editor.as_ref()?.take_draft()
    }

    fn root(&self) -> Result<std::path::PathBuf, String> {
        self.profile
            .as_ref()
            .map(|p| p.join("PaintBooth"))
            .map(Ok)
            .unwrap_or_else(paint_root)
    }

    fn background(&mut self, f: impl FnOnce() -> Result<Work, String> + Send + 'static) {
        let (send, receive) = mpsc::channel();
        self.worker = Some(receive);
        self.error = None;
        thread::spawn(move || {
            let _ = send.send(f());
        });
    }

    fn reload(&mut self) {
        self.cars.clear();
        self.selected = None;
        self.overrides.clear();
        self.catalog_folder.clear();
        let game = self.game;
        let folder = self.folder.trim().to_owned();
        let profile = self.root();
        self.background(move || {
            let explicit = (!folder.is_empty()).then_some(folder);
            game.catalog(
                PaintBoothHost::new(profile?.to_string_lossy().into_owned()),
                explicit,
            )
            .map(|(folder, cars)| Work::Catalog(folder, cars))
            .map_err(|e| e.to_string())
        });
    }

    fn accept_result(&mut self, ui: &egui::Ui) {
        let Some(job) = &self.worker else {
            return;
        };
        let result = match job.try_recv() {
            Err(mpsc::TryRecvError::Empty) => {
                ui.ctx().request_repaint_after(Duration::from_millis(75));
                return;
            }
            Err(mpsc::TryRecvError::Disconnected) => Err(L::get("ui.error.unknown")),
            Ok(result) => result,
        };
        self.worker = None;
        match result {
            Ok(Work::Catalog(folder, cars)) => {
                self.catalog_folder.clone_from(&folder);
                self.folder = folder;
                self.cars = cars;
            }
            Ok(Work::Overrides(slots)) => self.overrides = slots,
            Ok(Work::Showroom(url)) => {
                if let Some(view) = self.showroom.as_mut() {
                    view.url = Some(url);
                }
            }
            Ok(Work::Paint(url)) if self.browser_request => {
                ui.ctx().open_url(egui::OpenUrl::new_tab(url));
            }
            Ok(Work::Paint(url)) => {
                self.preview = Some(url);
                self.present(ui);
            }
            Ok(Work::GameEditor(editor)) => {
                self.surface = Default::default();
                self.preview = None;
                self.editor = Some(editor);
                self.present(ui);
            }
            Ok(Work::Restored) => self.error = None,
            Err(e) => self.error = Some(e),
        }
    }

    fn url(&self) -> Option<&str> {
        if let Some(view) = &self.showroom {
            return view.url.as_deref();
        }
        self.editor.as_ref().map(|e| e.url.as_str()).or(self.preview.as_deref())
    }

    fn selected_car(&self) -> Option<game_editor::Selection> {
        let car = self.cars.get(self.selected?).filter(|car| car.available)?;
        Some(game_editor::Selection {
            review: self.review,
            game: self.game,
            folder: self.catalog_folder.clone().into(),
            profile: self.root().ok()?,
            user: self.beam_user.clone().filter(|_| self.game == Game::BeamNg),
            car: car.clone(),
        })
    }

    fn selected_is_open(&self) -> bool {
        self.editor.as_ref().is_some_and(|e| self.selected_car().as_ref() == Some(e.selection.as_ref()))
    }

    fn close_game(&mut self) {
        if self.editor.is_some() {
            self.surface = Default::default();
            self.editor = None;
        }
    }

    fn present(&mut self, ui:&egui::Ui) {
        if self.browser_request {
            if let Some(url)=self.url() {
                ui.ctx().open_url(egui::OpenUrl::new_tab(url));
            }
        } else {
            self.show_library=false;
            self.detached=false;
        }
        ui.ctx().request_repaint();
    }

    pub(crate) fn open_shared(&mut self, item: SharedLivery, user: Option<i32>) {
        // Keep the local car and all edits alive while looking at a reference.
        self.showroom = Some(workspace::Showroom::default());
        self.show_library = false;
        self.detached = false;
        self.browser_request = false;
        self.background(move || view_shared(item, user).map(Work::Showroom).map_err(|e| e.to_string()));
    }

    fn open_painter(&mut self, demo: bool, browser: bool) {
        self.showroom = None;
        self.browser_request = browser;
        if let Some(selection) = self.selected_car().filter(|_| !demo) {
            // The profile owns one stable game editor port. Revoke its previous
            // installation key only when the driver actually opens another car.
            self.close_game();
            self.background(move || game_editor::Editor::start(selection).map(Work::GameEditor));
        } else {
            if !browser {
                self.close_game();
                self.surface = Default::default();
                self.preview = None;
            }
            let root = self.root();
            self.background(move || {
                Painter::demo(&L::lang(), &root?)
                    .map(|p| Work::Paint(p.url()))
                    .map_err(|e| e.to_string())
            });
        }
    }

    /// One library and one editor connection per profile, shared between both
    /// presentations. Moving the library never restarts the browser editor.
    pub fn ui(&mut self, ui: &mut egui::Ui) {
        if !self.show_library {
            self.accept_result(ui);
        }
        if !self.show_library {
            self.editor_ui(ui);
        } else if self.detached {
            ui.vertical_centered(|ui| {
                ui.add_space(16.);
                ui.label(L::get("ui.paintbooth.popped_out"));
                if look::red(ui, L::get("ui.paintbooth.dock"), true).clicked() {
                    self.detached = false;
                }
            });
        } else if self.library(ui) {
            self.detached = true;
        }
    }

    /// Returns true if the driver clicked the button to switch windows.
    pub(crate) fn library(&mut self, ui: &mut egui::Ui) -> bool {
        self.accept_result(ui);
        if !self.show_library {
            return false;
        }
        if !self.initialized && self.worker.is_none() {
            self.initialized = true;
            self.reload();
        }
        let idle = self.worker.is_none();
        let mut reload = false;
        let mut browser = false;
        let mut switch = false;
        look::card(white(0x10), 0, 15, 5).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing.x = 6.;
                let toggle = if self.detached { "ui.paintbooth.dock" } else { "ui.paintbooth.own_window" };
                let button = |ui: &mut egui::Ui, key, enabled| {
                    look::button(ui, L::get(key), 10., white(0x20), egui::Color32::WHITE, (12., 4.), enabled)
                };
                if look::red(ui, L::get("ui.paintbooth.editor"), idle).clicked() {
                    self.show_library = false;
                    self.detached = false;
                    ui.ctx().request_repaint();
                }
                switch = button(ui, toggle, true).clicked();
                reload = button(ui, "ui.paintbooth.reload", idle).clicked();
                browser = button(ui, "ui.paintbooth.browser", idle)
                    .on_hover_text(L::get("ui.paintbooth.browser_tip"))
                    .clicked();
                let hint = L::get("ui.paintbooth.hint");
                ui.add(egui::Label::new(look::text(&hint, 10., white(0xA0))).truncate().selectable(false))
                    .on_hover_text(hint);
            });
        });
        if reload {
            self.reload();
        }
        if browser {
            if self.selected_is_open() {
                if let Some(url) = self.url() {
                    ui.ctx().open_url(egui::OpenUrl::new_tab(url));
                }
            } else {
                self.open_painter(false, true);
            }
        }
        let size = ui.available_size();
        egui::Frame::new().fill(egui::Color32::from_rgb(0x10, 0x10, 0x14)).show(ui, |ui| {
            ui.set_min_size(size);
            egui::ScrollArea::vertical().id_salt("paint-viewport").show(ui, |ui| {
                let width = 560f32.min(ui.available_width() - 24.).max(200.);
                ui.add_space(14.);
                ui.horizontal(|ui| {
                    ui.add_space(((ui.available_width() - width) / 2.).max(12.));
                    ui.vertical(|ui| {
                        ui.set_width(width);
                        self.viewport(ui);
                    });
                });
                ui.add_space(14.);
            });
        });
        switch
    }

    /// The painter's area: what it says (starting, open in its own window, why it could not start), then the game's cars.
    fn viewport(&mut self, ui: &mut egui::Ui) {
        let message = if self.worker.is_some() {
            Some(L::get("ui.paintbooth.loading"))
        } else if let Some(error) = &self.error {
            Some(L::get_args("ui.paintbooth.failed", &[error.as_str().into()]))
        } else if self.surface.separate {
            Some(L::get("ui.paintbooth.popped_out"))
        } else {
            None
        };
        if let Some(message) = message {
            ui.vertical_centered(|ui| {
                ui.add(
                    egui::Label::new(look::text(message, 13., white(0xC0)))
                        .wrap()
                        .halign(egui::Align::Center)
                        .selectable(false),
                );
                if self.worker.is_some() {
                    ui.spinner();
                }
            });
            ui.add_space(14.);
        }
        let small = |ui: &mut egui::Ui, caption: String, enabled: bool| {
            look::button(ui, caption, 10., white(0x20), egui::Color32::WHITE, (10., 4.), enabled)
        };
        ui.add_enabled_ui(self.worker.is_none(), |ui| {
            look::card(white(0x08), 8, 12, 12).show(ui, |ui| {
                ui.set_width(ui.available_width());
                let before = self.game;
                ui.horizontal_wrapped(|ui| {
                    ui.spacing_mut().item_spacing.x = 4.;
                    for (game, name) in [
                        (Game::Ams2, "Automobilista 2"),
                        (Game::Assetto, "Assetto Corsa"),
                        (Game::BeamNg, "BeamNG.drive"),
                        (Game::Lmu, "Le Mans Ultimate"),
                    ] {
                        if look::sub_tab(ui, name, self.game == game) {
                            self.game = game;
                        }
                    }
                });
                if before != self.game {
                    self.folder.clear();
                    self.reload();
                    return;
                }
                ui.add_space(8.);
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 6.;
                    if small(ui, L::get("ui.linux.choose_folder"), true).clicked() {
                        if let Some(path) = rfd::FileDialog::new().pick_folder() {
                            self.folder = path.to_string_lossy().into_owned();
                            self.reload();
                        }
                    }
                    let path = ui.add(
                        egui::TextEdit::singleline(&mut self.folder)
                            .desired_width(ui.available_width())
                            .font(egui::FontId::proportional(11.)),
                    );
                    if path.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)) {
                        self.reload();
                    }
                });
                ui.add_space(6.);
                ui.horizontal(|ui| {
                    ui.add(egui::Label::new(look::text(L::get("ui.social.search"), 11., white(0xA0))).selectable(false));
                    ui.add(
                        egui::TextEdit::singleline(&mut self.search)
                            .desired_width(ui.available_width())
                            .font(egui::FontId::proportional(11.)),
                    );
                });
                ui.add_space(4.);
                let filter = self.search.trim().to_lowercase();
                let available: Vec<usize> = self
                    .cars
                    .iter()
                    .enumerate()
                    .filter_map(|(i, c)| {
                        (filter.is_empty() || c.name.to_lowercase().contains(&filter) || c.id.contains(&filter))
                            .then_some(i)
                    })
                    .collect();
                let mut selected = self.selected;
                egui::Frame::new().fill(white(0x06)).corner_radius(4).show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    egui::ScrollArea::vertical()
                        .id_salt("paint-cars")
                        .max_height(240.0)
                        .show_rows(ui, 18., available.len(), |ui, rows| {
                            ui.visuals_mut().selection.bg_fill = look::alpha(look::RED, 0x30);
                            for row in rows {
                                let i = available[row];
                                let car = &self.cars[i];
                                let color = if car.available { white(0xD0) } else { white(0x60) };
                                if ui
                                    .add(
                                        egui::Button::new(look::text(car.name.clone(), 11., color))
                                            .frame(false)
                                            .selected(selected == Some(i))
                                            .min_size(egui::vec2(ui.available_width(), 18.)),
                                    )
                                    .clicked()
                                {
                                    selected = Some(i);
                                }
                            }
                        });
                });
                if selected != self.selected {
                    self.selected = selected;
                    self.overrides.clear();
                    if let Some(i) = selected.filter(|_| self.game == Game::Ams2) {
                        let folder = self.catalog_folder.clone();
                        let id = self.cars[i].id.clone();
                        let profile = self.root();
                        self.background(move || {
                            Ams2Library::new(PaintBoothHost::new(profile?.to_string_lossy().to_string()))
                                .get_overrides(&folder, &id)
                                .map(|slots| {
                                    Work::Overrides(
                                        slots
                                            .into_iter()
                                            .map(|slot| {
                                                let name = slot.get("name").and_then(|n| n.as_str()).unwrap_or_default();
                                                let number = slot.get("id").and_then(|n| n.as_i32()).unwrap_or_default();
                                                format!("#{number}  {name}")
                                            })
                                            .collect(),
                                    )
                                })
                                .map_err(|e| e.to_string())
                        });
                    }
                }
                for slot in &self.overrides {
                    look::label(ui, slot.clone(), 10., white(0x90));
                }
                ui.add_space(8.);
                ui.horizontal_wrapped(|ui| {
                    ui.spacing_mut().item_spacing.x = 6.;
                    if let Some(car) = self.selected.and_then(|i| self.cars.get(i)).cloned() {
                        if look::red(ui, format!("{} · {}", car.name, L::get("ui.paintbooth.editor")), car.available).clicked() {
                            if self.selected_is_open() {
                                self.show_library=false;
                                self.detached=false;
                            } else {
                                self.open_painter(false,false);
                            }
                        }
                    }
                    if self.game == Game::Ams2 && small(ui, L::get("ui.paintbooth.ams2_key_file"), true).clicked() {
                        if let Some(keys) = rfd::FileDialog::new().add_filter("JSON", &["json"]).pick_file() {
                            if let Err(e) = self.root().and_then(|profile| game_ams2::select_keys(&profile, &keys)) {
                                self.error = Some(e);
                            }
                        }
                    }
                    if self.root().is_ok_and(|r| r.join("Backups/last").is_file())
                        && small(ui, L::get("ui.paintbooth.undo_install"), true).clicked()
                    {
                        self.close_game();
                        let root = self.root();
                        self.background(move || {
                            game_files::undo(&root?)?;
                            Ok(Work::Restored)
                        });
                    }
                });
                if self.game == Game::BeamNg {
                    if self.beam_user.is_none() {
                        self.beam_user = self
                            .root()
                            .ok()
                            .and_then(|r| std::fs::read_to_string(r.join("bng.user.txt")).ok())
                            .and_then(|p| {
                                crate::integrations::beam_folders(Some(std::path::Path::new(p.trim())))
                                    .into_iter()
                                    .next()
                            })
                            .or_else(|| crate::integrations::beam_folders(None).into_iter().next());
                    }
                    ui.add_space(6.);
                    ui.horizontal_wrapped(|ui| {
                        if small(ui, L::get("ui.paintbooth.bng_user"), true).clicked() {
                            if let Some(dir) = rfd::FileDialog::new().pick_folder() {
                                if let Some(p) = crate::integrations::beam_folders(Some(&dir)).into_iter().next() {
                                    self.close_game();
                                    if let Ok(root) = self.root() {
                                        if let Err(e) = game_files::atomic(&root.join("bng.user.txt"), p.to_string_lossy().as_bytes()) {
                                            self.error = Some(e);
                                        }
                                    }
                                    self.beam_user = Some(p);
                                } else {
                                    self.error = Some(L::get("ui.paintbooth.bng_user"));
                                }
                            }
                        }
                        if let Some(p) = &self.beam_user {
                            look::label(ui, p.display().to_string(), 10., white(0x80));
                        }
                    });
                }
            });
            ui.add_space(10.);
            look::card(white(0x08), 8, 12, 10).show(ui, |ui| {
                ui.set_width(ui.available_width());
                look::label(ui, L::get("ui.paintbooth.demo_notice"), 10., white(0x80));
                ui.add_space(6.);
                ui.horizontal_wrapped(|ui| {
                    if look::red(ui, L::get("ui.paintbooth.editor"), true).clicked() {
                        self.open_painter(true,false);
                    }
                    if small(ui, L::get("ui.paintbooth.browser"), true).clicked() {
                        self.open_painter(true,true);
                    }
                });
            });
        });
    }
}
#[cfg(test)]
mod game_tests;
