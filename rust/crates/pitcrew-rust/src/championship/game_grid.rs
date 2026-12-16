use super::look;
use super::season::{self, Snapshot};
use eframe::egui;
use pitcrew_core::{
    championship::{
        ams2_install, assetto_corsa_grid as ac, seed_data, ChampionshipEngine, DotNetRandom, Driver,
    },
    install::proton_paths,
    shared_memory::{ac_content_names, process_check},
};
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use serde::{Deserialize, Serialize};
use std::{
    fs,
    path::{Path, PathBuf},
    sync::Arc,
    time::Instant,
};

mod launch;
mod roster;
use launch::{Game, Launcher};
use roster::Roster;

const AC_ID: &str = "244210";

fn preset_directory(libraries: Option<&[PathBuf]>) -> PathBuf {
    proton_paths::local_app_data(AC_ID, libraries)
        .into_iter()
        .map(|p| p.join("AcTools Content Manager"))
        .find(|p| p.is_dir())
        .map(|p| p.join("Presets/Race Grids/PitCrew"))
        .unwrap_or_else(ac::default_preset_directory)
}

fn field(season: Option<&Snapshot>, count: usize, level: i32, lang: &str) -> (Vec<Driver>, String) {
    if let Some(s) = season.filter(|s| !s.state.drivers.is_empty()) {
        let language =
            seed_data::language_of_country(Some(s.state.drivers[0].country())).unwrap_or(lang);
        (
            s.engine()
                .build_race_export_snapshot(s.state.difficulty_level),
            language.into(),
        )
    } else {
        (
            ChampionshipEngine::generate_field(
                Some(lang),
                count.clamp(1, 30),
                level,
                &mut DotNetRandom::from_clock(),
            ),
            lang.into(),
        )
    }
}

fn export_ac(game: &Path, id: &str, drivers: &[Driver], output: &Path) -> Result<String, String> {
    let car = ac::read_cars(game)
        .into_iter()
        .find(|c| c.id == id)
        .ok_or_else(|| L::get("ui.ac_ai.no_cars"))?;
    ac::export(drivers, &car, output).map_err(|e| e.to_string())?;
    Ok(L::get_args(
        "ui.ac_ai.exported",
        &[
            drivers.len().into(),
            output
                .file_stem()
                .unwrap_or_default()
                .to_string_lossy()
                .as_ref()
                .into(),
            output.display().to_string().into(),
        ],
    ))
}

#[derive(Default, Serialize, Deserialize)]
#[serde(default)]
struct Settings {
    game_override: Option<PathBuf>,
    server_ai: Option<PathBuf>,
    // A round may be driven out of calendar order; the count of classified rounds still advances.
    championship: Option<(String, usize, PathBuf)>,
}

#[derive(Default)]
pub(super) struct GameGrid {
    profile: Option<PathBuf>,
    settings: Settings,
    game: Option<PathBuf>,
    cars: Vec<ac::AssettoCorsaGridCar>,
    selected: String,
    scanned: bool,
    roster: Roster,
    launcher: Launcher,
    retry_export: Option<Instant>,
    checked: u64,
    pub message: Option<String>,
}
impl GameGrid {
    fn load(&mut self, profile: &Path) {
        if self.profile.as_deref() == Some(profile) {
            return;
        }
        self.profile = Some(profile.into());
        self.settings = fs::read(profile.join("championship-grid-settings.json"))
            .ok()
            .and_then(|b| serde_json::from_slice(&b).ok())
            .unwrap_or_default();
        self.selected = fs::read(profile.join("assetto-corsa-ai.json"))
            .ok()
            .and_then(|b| serde_json::from_slice(&b).ok())
            .unwrap_or_default();
        self.scanned = false;
    }
    fn save(&self, file: &str, value: impl Serialize) -> Result<(), String> {
        let p = self
            .profile
            .as_ref()
            .ok_or_else(|| L::get("ui.sync.cancelled"))?;
        fs::create_dir_all(p).map_err(|e| e.to_string())?;
        season::replace_file(
            &p.join(file),
            &serde_json::to_vec(&value).map_err(|e| e.to_string())?,
        )
        .map_err(|e| e.to_string())
    }
    fn save_settings(&self) -> Result<(), String> {
        self.save("championship-grid-settings.json", &self.settings)
    }
    fn scan(&mut self, game: Option<PathBuf>) {
        self.cars = game.as_deref().map(ac::read_cars).unwrap_or_default();
        self.game = game;
        if !self.cars.iter().any(|c| c.id == self.selected) {
            self.selected = self.cars.first().map(|c| c.id.clone()).unwrap_or_default();
        }
        self.scanned = true;
    }
    fn export_ams2(
        &mut self,
        s: &Snapshot,
        folder: &Path,
        running: bool,
    ) -> Result<String, String> {
        if running {
            return Err(L::get_args("ui.rally.close_game_first", &["AMS2".into()]));
        }
        let result = roster::with_folder(folder, || s.export(folder))?;
        let completed = s
            .state
            .calendar
            .iter()
            .filter(|r| r.completed)
            .count()
            .max(s.captured_sessions.len());
        self.settings.championship =
            Some((s.state.season_id.clone(), completed, folder.to_owned()));
        self.save_settings()?;
        Ok(result)
    }
    fn refresh_export(&mut self, root: &Path, running: bool) -> Result<Option<String>, String> {
        let Some((id, count, folder)) = self.settings.championship.clone() else {
            return Ok(None);
        };
        let Some(s) = Snapshot::current(root)?.filter(|s| s.state.season_id == id) else {
            return Ok(None);
        };
        let completed = s
            .state
            .calendar
            .iter()
            .filter(|r| r.completed)
            .count()
            .max(s.captured_sessions.len());
        if completed <= count {
            return Ok(None);
        }
        if running {
            self.retry_export = Some(Instant::now() + std::time::Duration::from_secs(10));
            return Ok(None);
        }
        self.export_ams2(&s, &folder, false).map(Some)
    }
    pub fn tick(&mut self, root: &Path, api: &Arc<PitCrewApiClient>, recording: bool) {
        let Some(profile) = root.parent() else { return };
        self.load(profile);
        let rev = season::revision();
        if self.settings.championship.is_some()
            && !recording
            && (self.checked != rev || self.retry_export.is_some_and(|t| Instant::now() >= t))
        {
            self.retry_export = None;
            self.checked = rev;
            match self.refresh_export(root, ams2_running()) {
                Ok(Some(m)) => self.message = Some(format!("{} {}", L::get("ui.champ.field_updated").trim(), m)),
                Err(e) => {
                    self.message = Some(L::get_args("ui.champ.field_not_updated", &[e.into()]));
                    self.retry_export = Some(Instant::now() + std::time::Duration::from_secs(60));
                }
                _ => {}
            }
        }
        self.roster
            .tick(profile, api, self.settings.server_ai.as_deref(), recording);
    }
    pub fn suspend(&mut self) -> bool {
        self.roster.suspend()
    }

    fn prepare(&mut self) {
        if let Some(error) = self.launcher.poll() {
            self.message = Some(error);
        }
        if !self.scanned {
            self.scan(
                self.settings
                    .game_override
                    .clone()
                    .filter(|p| p.is_dir())
                    .or_else(ac_content_names::game_folder),
            );
        }
    }

    /// The Assetto Corsa box of the builder (C# AcAi*): the installed car, Export to Content Manager, the hint. Below it
    /// what the Rust build adds: read the cars again, pick the game folder, start the game through Steam.
    pub fn ac_ui(
        &mut self,
        ui: &mut egui::Ui,
        season: Option<&Snapshot>,
        count: usize,
        level: i32,
        recording: bool,
    ) {
        self.prepare();
        let mut export = false;
        ui.horizontal(|ui| {
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                export = look::red(ui, L::get("ui.ac_ai.export"), !self.cars.is_empty() && self.game.is_some()).clicked();
                ui.add_space(4.);
                let old = self.selected.clone();
                let shown = self
                    .cars
                    .iter()
                    .find(|c| c.id == self.selected)
                    .map(|c| c.display_name.clone())
                    .unwrap_or_else(|| {
                        if self.cars.is_empty() {
                            L::get("ui.ac_ai.no_cars")
                        } else {
                            self.selected.clone()
                        }
                    });
                egui::ComboBox::from_id_salt("ac-ai-car")
                    .width(ui.available_width().max(120.))
                    .selected_text(look::text(shown, 11., egui::Color32::WHITE))
                    .show_ui(ui, |ui| {
                        for c in &self.cars {
                            ui.selectable_value(&mut self.selected, c.id.clone(), &c.display_name);
                        }
                    })
                    .response
                    .on_hover_text(L::get("ui.ac_ai.car"));
                if self.selected != old {
                    if let Err(e) = self.save("assetto-corsa-ai.json", &self.selected) {
                        self.message = Some(e);
                    }
                }
            });
        });
        look::label(ui, L::get("ui.ac_ai.hint"), 10., look::white(0xA0));
        ui.horizontal_wrapped(|ui| {
            let small = |ui: &mut egui::Ui, caption: String| {
                look::button(ui, caption, 10., look::white(0x18), look::white(0xA0), (8., 3.), true)
            };
            if small(ui, L::get("ui.sync.refresh_list")).clicked() {
                self.scan(self.game.clone().or_else(ac_content_names::game_folder));
            }
            if small(ui, L::get("ui.linux.choose_folder")).clicked() {
                if let Some(p) = rfd::FileDialog::new().pick_folder() {
                    self.settings.game_override = Some(p.clone());
                    if let Err(e) = self.save_settings() {
                        self.message = Some(e);
                    }
                    self.scan(Some(p));
                }
            }
            self.launcher.ui(ui, Game::Ac, recording);
        });
        if export {
            let (drivers, lang) = field(season, count, level, &L::lang());
            let name = format!("PitCrew-{lang}-{}.cmpreset", self.selected);
            let mut dialog = rfd::FileDialog::new()
                .set_title(L::get("ui.ac_ai.export"))
                .set_file_name(name)
                .add_filter(
                    L::get("ui.ac_ai.filter")
                        .split('|')
                        .next()
                        .unwrap_or("Content Manager"),
                    &["cmpreset"],
                );
            let dir = preset_directory(None);
            if let Some(existing) = dir.ancestors().find(|p| p.is_dir()) {
                dialog = dialog.set_directory(existing);
            }
            if let (Some(game), Some(path)) = (self.game.as_ref(), dialog.save_file()) {
                self.message = Some(match export_ac(game, &self.selected, &drivers, &path) {
                    Ok(m) => {
                        self.roster.push = Some(lang);
                        m
                    }
                    Err(e) => L::get_args("ui.ac_ai.failed", &[e.into()]),
                });
            }
        }
    }

    /// The builder's "To game folder" (C# ChampExport_Click): the field as custom_ai_drivers.xml in AMS2's folder.
    pub fn export_to_game(&mut self, season: Option<&Snapshot>) -> String {
        let Some(s) = season else {
            return L::get("ui.champ.export_no_champ");
        };
        match ams2_install::custom_ai_drivers_dir() {
            Some(dir) => self.export_ams2(s, &dir, ams2_running())
                .unwrap_or_else(|e| L::get_args("ui.champ.export_failed", &[e.into()])),
            None => L::get("ui.champ.export_no_install"),
        }
    }

    /// What the Rust build adds for AMS2 under the builder: another export folder, keeping that grid up to date after
    /// each round, the dedicated server's AI folder, and starting the game through Steam.
    pub fn ams2_ui(&mut self, ui: &mut egui::Ui, season: Option<&Snapshot>, recording: bool) {
        self.prepare();
        let small = |ui: &mut egui::Ui, caption: String, enabled: bool| {
            look::button(ui, caption, 10., look::white(0x18), look::white(0xA0), (8., 3.), enabled)
        };
        ui.horizontal_wrapped(|ui| {
            if small(
                ui,
                format!("{} · AMS2 XML", L::get("ui.linux.choose_folder")),
                season.is_some() && !recording,
            )
            .clicked()
            {
                if let (Some(s), Some(dir)) = (season, rfd::FileDialog::new().pick_folder()) {
                    self.message = Some(self.export_ams2(s, &dir, ams2_running()).unwrap_or_else(|e| e));
                }
            }
            self.launcher.ui(ui, Game::Ams2, recording);
        });
        if let Some((_, _, dir)) = &self.settings.championship {
            let mut yes = true;
            if ui
                .checkbox(
                    &mut yes,
                    look::text(format!("{} · {}", L::get("ui.champ.update_grid"), dir.display()), 10., look::white(0xA0)),
                )
                .changed()
            {
                self.settings.championship = None;
                if let Err(e) = self.save_settings() {
                    self.message = Some(e);
                }
            }
        }
        let mut sync = self.settings.server_ai.is_some();
        if ui
            .checkbox(&mut sync, look::text(L::get("ui.champ.server_ai"), 10., look::white(0xA0)))
            .changed()
        {
            if sync {
                let mut dialog = rfd::FileDialog::new().set_title(L::get("ui.champ.server_ai"));
                if let Some(dir) = ams2_install::custom_ai_drivers_dir() {
                    if let Some(existing) = dir.ancestors().find(|p| p.is_dir()) {
                        dialog = dialog.set_directory(existing);
                    }
                }
                self.settings.server_ai = dialog.pick_folder();
            } else {
                self.settings.server_ai = None;
                self.roster.cancel();
            }
            self.roster.schedule_now();
            if let Err(e) = self.save_settings() {
                self.message = Some(e);
            }
        }
        if let Some(dir) = &self.settings.server_ai {
            ui.horizontal_wrapped(|ui| {
                look::label(ui, dir.display().to_string(), 10., look::white(0x80));
                if small(ui, L::get("x.sync_now"), true).clicked() {
                    self.roster.schedule_now();
                }
            });
            if let Some(m) = &self.roster.message {
                look::label(ui, m.clone(), 10., look::white(0x80));
            }
        }
    }
}fn ams2_running() -> bool {
    process_check::any_running(["AMS2", "AMS2AVX"])
}
#[cfg(test)]
mod tests;
