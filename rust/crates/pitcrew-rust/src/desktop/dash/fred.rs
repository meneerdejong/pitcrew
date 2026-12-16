//! DASH TAB 3: Fred & Ed, race commentary (MainWindow.xaml "DASH TAB 3": sub-tabs reports and real races), one
//! scrolling page with a margin of 15. Reports: the title, the session list with Fred & Ed's commentary on the session
//! picked (sessions), its race report (session and rating tiles, lap times) and what Fred says live or over a played
//! recording (broadcast). Real races: series, season, the races and a race's report (broadcast).
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_fred(&mut self, ui: &mut egui::Ui, s: &Snapshot) {
        if self.account.pending.is_some() || self.account.api.user_id() != self.profile {
            self.broadcast = Default::default();
            ui.spinner();
            return;
        }
        self.broadcast.bind(&self.store);
        egui::ScrollArea::vertical()
            .id_salt("DashScroll3")
            .auto_shrink([false, false])
            .show(ui, |ui| {
                egui::Frame::new().inner_margin(egui::Margin::same(15)).show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    match self.broadcast.sub_tabs(ui) {
                        crate::broadcast::FredTab::Reports => {
                            let selected = if self.sessions.fred_index(ui) {
                                self.dash_sessions(ui, s);
                                self.broadcast.report(ui, &mut self.sessions, &self.account.api);
                                self.sessions.selected_recording()
                            } else {
                                self.broadcast.close_report();
                                None
                            };
                            if let Some(on) = self.broadcast.ui(
                                ui,
                                &s.broadcast,
                                s.live.game.is_some(),
                                selected,
                                &self.store,
                                &self.responses,
                                self.speech.as_ref(),
                            ) {
                                let _ = self.worker.stop.send(WorkerCommand::ReplayViewing(on));
                            }
                        }
                        crate::broadcast::FredTab::RealRaces => {
                            self.broadcast.real_races(ui, &self.account.api);
                        }
                    }
                });
            });
    }
}
