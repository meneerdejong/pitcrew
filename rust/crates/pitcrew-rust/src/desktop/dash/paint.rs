//! DASH TAB 7: PaintBooth, the livery painter (MainWindow.xaml "DASH TAB 7", MainWindow.PaintBooth.cs).
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_paint(&mut self, ui: &mut egui::Ui, _s: &Snapshot) {
        self.paint.ui(ui);
    }
}

impl Desktop {
    /// This viewport stays open when another dashboard page or just the HUD is visible.
    pub(in crate::desktop) fn paint_window(&mut self, ctx: &egui::Context) {
        if !self.paint.detached {
            return;
        }
        let title = L::get("x.paintbooth");
        let text = self.scale.text;
        let (dock, closed) = ctx.show_viewport_immediate(
            egui::ViewportId::from_hash_of(("pitcrew-paint", self.profile)),
            egui::ViewportBuilder::default()
                .with_title(title.clone())
                .with_inner_size([900., 650.])
                .with_min_inner_size([520., 320.]),
            |ctx, class| {
                let mut dock = false;
                let mut draw = |ui: &mut egui::Ui| {
                    dock = scale::at(ui, text, "paint-library", |ui| self.paint.library(ui));
                };
                let closed = if class == egui::ViewportClass::Embedded {
                    let mut open = true;
                    egui::Window::new(title.clone())
                        .open(&mut open)
                        .default_size([760., 550.])
                        .show(ctx, &mut draw);
                    !open
                } else {
                    egui::CentralPanel::default().show(ctx, &mut draw);
                    ctx.input(|i| i.viewport().close_requested())
                };
                (dock, closed)
            },
        );
        // The detached library can finish opening a car while the dashboard
        // is on another tab, or when only the HUD is visible.
        let opened_editor = !self.paint.detached;
        if dock || closed || opened_editor {
            self.paint.detached = false;
            // Clicking the window close button should leave the current page alone.
            if dock || opened_editor {
                self.mini = false;
                self.dashboard = true;
                self.dash = DashTab::PaintBooth;
            }
            ctx.request_repaint();
        }
    }
}
