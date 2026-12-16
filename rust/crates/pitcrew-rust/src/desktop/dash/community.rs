//! DASH TAB 4: Community (MainWindow.xaml "DASH TAB 4: Chat & Community": sub-tabs Paddock, Text, Voice, Forum,
//! Players and teams, Showroom). The page lives in `crate::community`; the Voice sub-tab draws `crate::voice`.
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_community(&mut self, ui: &mut egui::Ui, _s: &Snapshot) {
        self.community.ui(ui, &self.account.api, &mut self.voice, &self.store);
    }
}
