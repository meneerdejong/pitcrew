//! DASH TAB 1: Jack, driving metrics (MainWindow.xaml "DASH TAB 1: Jack - Driving Metrics"): the circuit and telemetry
//! comparison, control with what Jack's focus rests on, braking zones, Jack's advice, sector times and corner analysis
//! for the session the track-and-car bar chose.
use super::*;

impl Desktop {
    pub(in crate::desktop) fn dash_jack(&mut self, ui: &mut egui::Ui, s: &Snapshot) {
        self.sessions.jack_ui(ui, &mut self.account, s.jack_evidence.as_deref());
    }
}
