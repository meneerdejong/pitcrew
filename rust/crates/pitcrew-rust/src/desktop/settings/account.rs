//! TAB 0: Account & Sync (MainWindow.xaml "TAB 0: Account & Sync").
use super::*;

impl Desktop {
    pub(in crate::desktop) fn settings_account(&mut self, ui: &mut egui::Ui) {
        crate::account::look::page(ui, |ui| self.account.ui(ui, &self.store));
    }
}
