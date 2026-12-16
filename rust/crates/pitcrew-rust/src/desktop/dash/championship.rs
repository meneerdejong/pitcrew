//! DASH TAB 6: Championship (MainWindow.xaml "DASH TAB 6: Championship", with the championship builder).
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_championship(&mut self, ui: &mut egui::Ui, s: &Snapshot) {
        if let Some(error) = &s.championship_error {
            ui.colored_label(RED, error);
        }
        egui::ScrollArea::vertical().id_salt("season-page").show(ui, |ui| self.championship.ui(ui, &self.account.api));
    }
}
