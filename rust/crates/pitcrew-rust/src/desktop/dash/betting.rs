//! DASH TAB 9: Betting (MainWindow.xaml "DASH TAB 9: Betting").
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_betting(&mut self, ui: &mut egui::Ui, _s: &Snapshot) {
        if self.account.pending.is_none() && !self.account.delete_requested() && !self.account.delete_paused_worker() && self.account.api.user_id() == self.profile {
            self.sessions.betting.ui(ui, &self.account.api, &profile_root(&self.root, self.profile));
        } else {
            ui.spinner();
        }
    }
}
