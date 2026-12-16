//! TAB 5: VR (MainWindow.xaml "TAB 5: VR": the overlay in the headset, its place, status and headset audio).
use super::*;

impl Desktop {
    pub(in crate::desktop) fn settings_vr(&mut self, ui: &mut egui::Ui) {
        crate::account::look::page(ui, |ui| self.overlays.settings(ui, &self.root, true));
    }
}
