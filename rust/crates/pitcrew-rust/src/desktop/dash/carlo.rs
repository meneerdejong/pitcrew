//! DASH TAB 2: Carlo, setup (MainWindow.xaml "DASH TAB 2: Carlo - Setup", with the setup options at its end): one
//! scrolling page with a margin of 15. From the top: the header, the race plan, the strategy, the setup advice of the
//! last stint and the setup test (engineering), then the session list with Carlo's summary and the session's setup
//! panels (sessions, engineering::session_advice), and at the end the car's setup options (garage).
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_carlo(&mut self, ui: &mut egui::Ui, s: &Snapshot) {
        egui::ScrollArea::vertical()
            .id_salt("DashScroll2")
            .auto_shrink([false, false])
            .show(ui, |ui| {
                egui::Frame::new().inner_margin(egui::Margin::same(15)).show(ui, |ui| {
                    let content = ui.available_width();
                    ui.set_min_width(content);
                    crate::engineering::ui(
                        ui,
                        &self.worker.carlo,
                        &self.store,
                        s.engineering.as_ref(),
                        s.garage.as_deref(),
                    );
                    self.dash_sessions(ui, s);
                    ui.set_width(content);
                    self.sessions.carlo_panels(ui, |ui, game, car, picture| {
                        self.car_drawing.ui(ui, profile_root(&self.root, self.profile), game, car, picture);
                    });
                    ui.set_width(content);
                    ui.add_space(12.);
                    let worker = &self.worker;
                    self.garage.ui(ui, s.garage.as_ref(), &profile_root(&self.root, self.profile), &worker.garage_votes, |edit| {
                        let _ = worker.stop.send(WorkerCommand::Garage(edit));
                    });
                });
            });
    }
}
