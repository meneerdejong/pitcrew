//! The native renderer is never the owner of the car catalog or game files.
use super::{embedded, look, white, PaintPage, L};
use eframe::egui;

#[derive(Default)]
pub(super) struct Showroom {
    pub(super) url: Option<String>,
    surface: embedded::Surface,
}

impl PaintPage {
    fn current_surface(&mut self) -> &mut embedded::Surface {
        self.showroom
            .as_mut()
            .map_or(&mut self.surface, |s| &mut s.surface)
    }

    fn return_to_editor(&mut self) {
        self.showroom = None;
        self.error = None;
        if self.surface.window_only {
            self.surface.separate = true;
        }
    }

    pub(super) fn editor_ui(&mut self, ui: &mut egui::Ui) {
        if self.url().is_none() && self.worker.is_none() && self.error.is_none() {
            self.open_painter(true, false);
        }
        let idle = self.worker.is_none();
        let loaded = self.url().is_some();
        let unavailable = self.current_surface().error.is_some();
        look::card(white(0x10), 0, 12, 5).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing.x = 6.;
                if look::red(ui, L::get("ui.paintbooth.library"), idle).clicked() {
                    self.return_to_editor();
                    self.show_library = true;
                    ui.ctx().request_repaint();
                }
                let button = |ui: &mut egui::Ui, key, enabled| {
                    look::button(
                        ui,
                        L::get(key),
                        10.,
                        white(0x20),
                        egui::Color32::WHITE,
                        (10., 4.),
                        enabled,
                    )
                };
                if self.showroom.is_some() && button(ui, "ui.paintbooth.editor", idle).clicked() {
                    self.return_to_editor();
                    ui.ctx().request_repaint();
                    return;
                }
                if !self.current_surface().window_only || !self.current_surface().separate {
                    let toggle = if self.current_surface().separate {
                        "ui.paintbooth.dock"
                    } else {
                        "ui.paintbooth.own_window"
                    };
                    if button(ui, toggle, loaded && !unavailable).clicked() {
                        let surface = self.current_surface();
                        surface.separate = !surface.separate;
                    }
                }
                if button(
                    ui,
                    "ui.paintbooth.reload",
                    idle && (loaded || self.showroom.is_none()),
                )
                .clicked()
                {
                    if loaded {
                        self.current_surface().reload()
                    } else {
                        self.open_painter(false, false)
                    }
                }
                if button(ui, "ui.paintbooth.browser", loaded)
                    .on_hover_text(L::get("ui.paintbooth.browser_tip"))
                    .clicked()
                {
                    if let Some(url) = self.url() {
                        ui.ctx().open_url(egui::OpenUrl::new_tab(url));
                    }
                }
                let text = if self.showroom.is_some() {
                    L::get("ui.gallery.open")
                } else if let Some(editor) = &self.editor {
                    editor.selection.car.name.clone()
                } else {
                    L::get("ui.paintbooth.demo_notice")
                };
                ui.add(egui::Label::new(look::text(&text, 10., white(0xB0))).truncate())
                    .on_hover_text(text);
            });
        });
        if self.show_library {
            return;
        }
        self.current_surface().rect = Some(embedded::screen_rect(ui));
        let error = self
            .current_surface()
            .error
            .as_deref()
            .map(L::get)
            .or_else(|| {
                self.error
                    .as_ref()
                    .map(|message| L::get_args("ui.paintbooth.failed", &[message.as_str().into()]))
            });
        ui.vertical_centered(|ui| {
            ui.add_space(28.);
            if let Some(error) = error {
                ui.label(error);
            } else if self.current_surface().separate {
                ui.label(L::get("ui.paintbooth.popped_out"));
            } else if self.current_surface().window_only {
                if look::red(ui, L::get("ui.paintbooth.own_window"), loaded).clicked() {
                    self.current_surface().separate = true;
                }
            } else if self.current_surface().loading() {
                ui.spinner();
                ui.label(L::get("ui.paintbooth.loading"));
            }
        });
    }

    pub(crate) fn active_car(&self) -> Option<(&str, &str)> {
        if self.surface.loading() || self.surface.error.is_some() {
            return None;
        }
        self.editor.as_ref()?.car()
    }

    pub(crate) fn apply_project(&mut self, project: super::PaintProject) -> Result<(), String> {
        if self.active_car().is_none() {
            return Err(L::get("ui.gallery.error"));
        }
        self.editor
            .as_ref()
            .ok_or_else(|| L::get("ui.gallery.error"))?
            .apply(project)?;
        self.show_library = false;
        self.detached = false;
        self.return_to_editor();
        Ok(())
    }

    /// Called even when another tab is open. An absent rect means hide the
    /// embedded surface, while a detached window stays independent of the HUD.
    pub(crate) fn finish_frame(&mut self, ctx: &egui::Context, frame: &eframe::Frame) {
        if self.surface.finishing(ctx) {
            return;
        }
        if self.showroom.is_none() && self.editor.is_none() && self.preview.is_none() {
            return;
        }
        let Ok(root) = self.root() else { return };
        let parent = embedded::parent(frame);
        if let Some(view) = &mut self.showroom {
            if let Some(url) = &view.url {
                view.surface
                    .update(ctx, parent, url, root.join("Showroom/WebView"));
            }
            // Keep at most one visible renderer. A hidden local editor can
            // still accept a matching selection from the native gallery.
            self.surface.separate = false;
            self.surface.rect = None;
        }
        let Some(url) = self
            .editor
            .as_ref()
            .map(super::game_editor::Editor::embedded_url)
            .or(self.preview.as_deref())
        else {
            return;
        };
        // The original autosave key contains only the car identifier. AC and
        // BeamNG, for example, can both have a car named "racer".
        let data = root.join("WebView");
        let data = match &self.editor {
            Some(editor) => data.join(editor.selection.name()),
            None => data.join("demo"),
        };
        self.surface.update(ctx, parent, url, data);
    }
}
