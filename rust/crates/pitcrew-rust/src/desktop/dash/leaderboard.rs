//! DASH TAB 5: Leaderboard (MainWindow.xaml "DASH TAB 5: Leaderboard"): XP, safety, fastest laps, quiz, drift,
//! destruction, rally and the PitCrew server, in a ScrollViewer.
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_leaderboard(&mut self, ui: &mut egui::Ui, _s: &Snapshot) {
        egui::ScrollArea::vertical().id_salt("dash-leaderboard").auto_shrink([false, false]).show(ui, |ui| {
            self.community.leaderboard_page(ui, &self.account.api);
        });
    }
}
