//! Carlo's garage settings belong to the currently observed car and driver profile.
use eframe::egui;
use pitcrew_core::setup::{
    setup_options, Axle, CarSetupProfile, SetupCapabilityCar, SetupLimit, SetupOptionRow,
    SetupOptionState,
};
use pitcrew_services::phrases::L;
use std::collections::HashMap;
use std::path::Path;
use std::sync::Arc;
use std::time::{Duration, Instant};

pub mod community;
mod watcher;
pub(crate) use watcher::capture_game_window;
pub use watcher::Watcher;

#[derive(Clone)]
pub struct Edit {
    pub identity: SetupCapabilityCar,
    row: SetupOptionRow,
    available: bool,
    low: String,
    high: String,
}

impl crate::drive::Drive<'_> {
    pub fn garage_car(&self) -> Option<&CarSetupProfile> {
        self.engine()
            .engineer()?
            .car()
            .filter(|car| !car.car.trim().is_empty())
    }

    pub fn garage_edit(&mut self, edit: Edit) {
        let car = self.garage_car().and_then(identity);
        if car.as_ref() == Some(&edit.identity) {
            self.engine_mut()
                .set_setup_option(&edit.row, edit.available, &edit.low, &edit.high);
        }
    }
}

fn identity(car: &CarSetupProfile) -> Option<SetupCapabilityCar> {
    SetupCapabilityCar::from(&car.game, &car.car, &car.car_class)
}

#[derive(Default)]
pub struct Garage {
    car: Option<Arc<CarSetupProfile>>,
    pending: Vec<Edit>,
    due: Option<Instant>,
    rows: Vec<SetupOptionState>,
    shown: HashMap<Vec<&'static str>, &'static str>,
}

impl Garage {
    // MainWindow.SetupOptions.Queue. Only the completed range should reach disk and the vote service.
    const TYPING_DELAY: Duration = Duration::from_millis(800);

    fn queue(&mut self, edit: Edit, now: Instant) {
        self.pending
            .retain(|e| e.identity == edit.identity && e.row != edit.row);
        self.pending.push(edit);
        self.due = Some(now + Self::TYPING_DELAY);
    }

    pub fn take_due(&mut self, now: Instant, force: bool) -> Vec<Edit> {
        if self.due.is_some_and(|at| force || now >= at) {
            self.due = None;
            std::mem::take(&mut self.pending)
        } else {
            Vec::new()
        }
    }

    // SetupOptionsView.ShownPage groups games that use the same garage layout.
    fn shown_page(&self, pages: &[&'static str]) -> &'static str {
        self.shown
            .get(pages)
            .copied()
            .or_else(|| pages.first().copied())
            .unwrap_or_default()
    }

    /// The car's setup options at the end of Carlo's page (CarloSetupOptionsBorder, MainWindow.SetupOptions.cs): per
    /// setting of this game a tick (the car has it), the lowest and the highest step typed in, and between them where
    /// the setting is now when the game says, on tabs as the game's garage has its pages.
    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        car: Option<&Arc<CarSetupProfile>>,
        folder: &Path,
        votes: &community::Community,
        mut on_edit: impl FnMut(Edit),
    ) {
        use crate::engineering::style::{self, Card, PINK, RED, TEAL};
        Card::new().bar(RED).show(ui, |ui| {
            style::title(ui, L::get("ui.setup.options.title"), PINK, 4.);
            let found = car.and_then(|c| identity(c).map(|key| (c, key)));
            let car_line = found.as_ref().map_or_else(
                || L::get("ui.setup.options.no_car"),
                |(c, _)| {
                    L::get_args(
                        "ui.setup.options.car",
                        &[c.car.as_str().into(), c.game.as_str().into()],
                    )
                },
            );
            ui.add(
                egui::Label::new(style::text(car_line, 11., style::white(0xE0)).strong()).wrap(),
            );
            ui.add_space(4.);
            style::wrap(ui, L::get("ui.setup.options.hint"), 10., style::white(0xA0));
            ui.add_space(8.);
            let Some((car, key)) = found else {
                self.car = None;
                return;
            };
            if !self.car.as_ref().is_some_and(|old| Arc::ptr_eq(old, car)) {
                // Not while the driver types in one of the boxes (RefreshSetupOptions).
                let focus = ui.memory(|m| m.focused().is_some());
                let same = self.car.as_ref().and_then(|c| identity(c)).as_ref() == Some(&key);
                if !same || !focus {
                    self.rows = setup_options::read(
                        car,
                        &car.game,
                        &folder.join("carlo_setup_overrides.json"),
                    );
                    self.car = Some(car.clone());
                }
            }
            let pages = setup_options::pages(setup_options::for_game(&car.game));
            let mut shown = self.shown_page(&pages);
            let dim = style::white(0x90);
            if pages.len() > 1 {
                ui.horizontal_wrapped(|ui| {
                    ui.spacing_mut().item_spacing = egui::vec2(4., 2.);
                    for page in &pages {
                        let on = shown == *page;
                        let tab = egui::Frame::new()
                            .fill(if on { RED } else { style::white(0x18) })
                            .corner_radius(3)
                            .inner_margin(egui::Margin::symmetric(8, 3))
                            .show(ui, |ui| {
                                ui.add(
                                    egui::Label::new(
                                        style::text(
                                            L::get(page),
                                            11.,
                                            if on { egui::Color32::WHITE } else { dim },
                                        )
                                        .strong(),
                                    )
                                    .selectable(false),
                                );
                            });
                        if ui
                            .interact(
                                tab.response.rect,
                                ui.id().with(("setup-page", *page)),
                                egui::Sense::click(),
                            )
                            .on_hover_cursor(egui::CursorIcon::PointingHand)
                            .clicked()
                        {
                            shown = page;
                            self.shown.insert(pages.clone(), shown);
                        }
                    }
                });
                ui.add_space(4.);
            }
            // The columns of SetupOptionsView.Line: the name (*), 64, 84, 64.
            let row_height = 22.;
            let label_width = (ui.available_width() - 64. - 84. - 64.).max(80.);
            let cell = |ui: &mut egui::Ui, width: f32, add: &mut dyn FnMut(&mut egui::Ui)| {
                ui.allocate_ui_with_layout(
                    egui::vec2(width, row_height),
                    egui::Layout::centered_and_justified(egui::Direction::LeftToRight),
                    |ui| add(ui),
                );
            };
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 0.;
                ui.allocate_space(egui::vec2(label_width, 12.));
                for (col, width) in [("lowest", 64.), ("now", 84.), ("highest", 64.)] {
                    cell(ui, width, &mut |ui| {
                        ui.label(style::text(
                            L::get(&format!("ui.setup.options.{col}")),
                            9.,
                            dim,
                        ));
                    });
                }
            });
            let mut section = String::new();
            let mut edits = Vec::new();
            let mut flush = false;
            for s in self.rows.iter_mut().filter(|s| s.row.page == shown) {
                if section != s.row.section {
                    section.clone_from(&s.row.section);
                    if !section.is_empty() {
                        ui.add_space(6.);
                        ui.label(style::text(L::get(&section).to_uppercase(), 9., TEAL).strong());
                        ui.add_space(1.);
                    }
                }
                let name = label(&s.row);
                let limit = setup_options::limit_at(s.current.as_deref(), &s.low, &s.high);
                let mut changed = false;
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 0.;
                    ui.allocate_ui_with_layout(
                        egui::vec2(label_width, row_height),
                        egui::Layout::left_to_right(egui::Align::Center),
                        |ui| {
                            ui.set_width(label_width);
                            let check = ui.checkbox(
                                &mut s.available,
                                style::text(&name, 11., egui::Color32::WHITE),
                            );
                            flush |= check.changed();
                            changed |= check.changed();
                            check.on_hover_ui(|ui| {
                                ui.strong(&name);
                                for line in votes.details(car, &key, s.row.param, s.row.axle) {
                                    ui.label(line);
                                }
                            });
                        },
                    );
                    let available = s.available;
                    let mut boxed = |ui: &mut egui::Ui,
                                     value: &mut String,
                                     bound: &str,
                                     lit: bool| {
                        cell(ui, 64., &mut |ui| {
                            ui.scope(|ui| {
                                let border = if lit { RED } else { style::white(0x40) };
                                let v = ui.visuals_mut();
                                v.extreme_bg_color = style::white(0x20);
                                v.widgets.inactive.bg_stroke = egui::Stroke::new(1.0_f32, border);
                                v.widgets.hovered.bg_stroke = egui::Stroke::new(1.0_f32, border);
                                ui.add_space(3.);
                                let field = ui
                                    .add_enabled(
                                        available,
                                        egui::TextEdit::singleline(value)
                                            .id_salt((&key, s.row.param, s.row.axle, bound))
                                            .desired_width(58.)
                                            .horizontal_align(egui::Align::Center)
                                            .char_limit(64),
                                    )
                                    .on_hover_text(format!("{name}: {}", L::get(bound)));
                                changed |= field.changed();
                                flush |= field.lost_focus();
                            });
                        });
                    };
                    boxed(
                        ui,
                        &mut s.low,
                        "ui.setup.options.lowest",
                        limit == Some(SetupLimit::AtMin),
                    );
                    let now = s.current.clone();
                    cell(ui, 84., &mut |ui| {
                        ui.add(
                            egui::Label::new(style::text(
                                now.as_deref().unwrap_or("—"),
                                11.,
                                if now.is_some() {
                                    egui::Color32::WHITE
                                } else {
                                    dim
                                },
                            ))
                            .truncate(),
                        );
                    });
                    boxed(
                        ui,
                        &mut s.high,
                        "ui.setup.options.highest",
                        limit == Some(SetupLimit::AtMax),
                    );
                });
                if changed {
                    edits.push(Edit {
                        identity: key.clone(),
                        row: s.row.clone(),
                        available: s.available,
                        low: s.low.clone(),
                        high: s.high.clone(),
                    });
                }
            }
            let now = Instant::now();
            for edit in edits {
                self.queue(edit, now);
            }
            if flush {
                for edit in self.take_due(now, true) {
                    on_edit(edit);
                }
            } else if let Some(at) = self.due {
                ui.ctx()
                    .request_repaint_after(at.saturating_duration_since(now));
            }
        });
    }
}

/// SetupOptionsView.Label: the setting's name with a capital, and its axle unless the page is of one axle.
fn label(row: &SetupOptionRow) -> String {
    let name = L::get(&row.label_key);
    let mut chars = name.chars();
    let name = chars
        .next()
        .map(|c| c.to_uppercase().collect::<String>() + chars.as_str())
        .unwrap_or_default();
    if row.page.ends_with(".front") || row.page.ends_with(".rear") {
        return name;
    }
    match row.axle {
        Axle::Front => format!("{name} · {}", L::get("ui.setup.options.front")),
        Axle::Rear => format!("{name} · {}", L::get("ui.setup.options.rear")),
        _ => name,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn typing_coalesces_by_setting_and_focus_loss_or_ticks_flush_all() {
        let mut garage = Garage::default();
        let now = Instant::now();
        let edit = |i: usize, low: &str| Edit {
            identity: SetupCapabilityCar::from("AC", "GT", "").unwrap(),
            row: setup_options::for_game("AC")[i].clone(),
            available: true,
            low: low.into(),
            high: "3.0".into(),
        };
        garage.queue(edit(0, "1"), now);
        garage.queue(edit(0, "1.25"), now + Duration::from_millis(500));
        assert!(garage
            .take_due(now + Duration::from_millis(1299), false)
            .is_empty());
        let edits = garage.take_due(now + Duration::from_millis(1300), false);
        assert_eq!(edits.len(), 1);
        assert_eq!(edits[0].low, "1.25");
        garage.queue(edit(1, "2"), now);
        garage.queue(edit(2, "3"), now);
        assert_eq!(garage.take_due(now, true).len(), 2);
        assert!(garage.take_due(now, true).is_empty());
    }

    #[test]
    fn changing_sim_keeps_the_drivers_tab_in_each_garage() {
        let pages = |game: &str| setup_options::pages(setup_options::for_game(game));
        let ams = pages("Automobilista 2");
        let rr = pages("RaceRoom");
        let mut garage = Garage::default();
        assert_eq!(garage.shown_page(&ams), ams[0]);
        garage.shown.insert(ams.clone(), ams[1]);
        assert_eq!(garage.shown_page(&rr), rr[0]);
        garage.shown.insert(rr.clone(), rr[1]);
        assert_eq!(garage.shown_page(&pages("AMS2")), ams[1]);
        assert_eq!(garage.shown_page(&pages("R3E")), rr[1]);
    }
}
