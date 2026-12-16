//! DASH TAB 0: Overview (MainWindow.xaml "DASH TAB 0: Overzicht": welcome and ratings, the first ride and the experiment
//! of the week, stats, rating chart, recent sessions). A recent session opens on Jack's tab.
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_overview(&mut self, ui: &mut egui::Ui, s: &Snapshot) {
        let online = self.account.api.is_logged_in();
        let Self { sessions, account, first_ride, store, speech, experiment, worker, .. } = self;
        let mut open_jack = false;
        let opened = sessions.overview_ui(ui, account, s.session_id, |ui| {
            open_jack = first_ride.ui(ui, store, speech.as_ref(), s.live.game.is_some(), s.focus);
            experiment.ui(ui, &worker.experiment, online);
        });
        if opened || open_jack {
            self.dash = DashTab::Jack;
        }
    }
}
