//! TAB 2: AI (MainWindow.xaml "TAB 2: AI").
use super::*;

impl Desktop {
    pub(in crate::desktop) fn settings_ai(&mut self, ui: &mut egui::Ui) {
        crate::account::look::page(ui, |ui| self.ai.ui(ui, &self.store));
    }
}
