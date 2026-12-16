//! DASH TAB 10: Quiz (MainWindow.xaml "DASH TAB 10: Quiz"): the quiz on the left, your stats and the top players on
//! the right, in a ScrollViewer.
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_quiz(&mut self, ui: &mut egui::Ui, _s: &Snapshot) {
        egui::ScrollArea::vertical().id_salt("dash-quiz").auto_shrink([false, false]).show(ui, |ui| {
            self.community.quiz_page(ui, &self.account.api);
        });
    }
}
