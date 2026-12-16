//! TAB 6: Coaches (MainWindow.xaml "TAB 6: Coaches": Jack, Carlo and Fred on or off and what they say).
use super::*;

impl Desktop {
    pub(in crate::desktop) fn settings_coaches(&mut self, ui: &mut egui::Ui) {
        match self.coaches.ui(ui, &self.store) {
            Ok(true) => { let _ = self.worker.stop.send(WorkerCommand::Coaches(self.coaches.clone())); }
            Err(e) => { ui.colored_label(RED, e); }
            _ => (),
        }
    }
}
