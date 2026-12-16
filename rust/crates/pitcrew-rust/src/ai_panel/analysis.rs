use crate::account::look;
use eframe::egui;
use pitcrew_services::{ai::AiChatService, phrases::L, storage::LocalTelemetryStore};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc,
};
#[derive(Default)]
pub(super) struct Analysis {
    tracks: Vec<String>,
    track: Option<String>,
    cancel: Arc<AtomicBool>,
    pending: Option<mpsc::Receiver<Result<String, String>>>,
    result: Option<Result<String, String>>,
    seen: Option<std::time::Instant>,
}
impl Drop for Analysis {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}
impl Analysis {
    pub fn busy(&self) -> bool {
        self.pending.is_some()
    }

    fn cancel(&mut self) {
        self.cancel.store(true, Ordering::Release);
        self.pending = None;
    }

    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        service: &Arc<AiChatService>,
        profile: &super::profile::Profile,
    ) {
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok(result) => {
                    self.result = Some(result);
                    self.pending = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.result = Some(Err(L::get("ui.ai.analysis_failed")));
                    self.pending = None;
                }
                Err(mpsc::TryRecvError::Empty) => {}
            }
        }
        // The C# AI ACTIONS column: the circuits are read again whenever the page comes back into view.
        if self
            .seen
            .is_none_or(|t| t.elapsed() > std::time::Duration::from_secs(1))
        {
            self.tracks = store.get_distinct_tracks();
            if self
                .track
                .as_ref()
                .is_some_and(|t| !self.tracks.contains(t))
            {
                self.track = None;
            }
        }
        self.seen = Some(std::time::Instant::now());
        look::text(ui, L::get("x.direct_ai_analysis"), 10., 0x80);
        look::text(
            ui,
            L::get("x.select_a_track_for_a_targeted_analysis_o"),
            9.,
            0x50,
        );
        ui.add_space(3.);
        ui.add_enabled_ui(self.pending.is_none(), |ui| {
            egui::ComboBox::from_id_salt("jack_analysis_track")
                .width(260f32.min(ui.available_width()))
                .selected_text(
                    self.track
                        .clone()
                        .unwrap_or_else(|| L::get("ui.ai.all_tracks")),
                )
                .show_ui(ui, |ui| {
                    ui.selectable_value(&mut self.track, None, L::get("ui.ai.all_tracks"));
                    for track in &self.tracks {
                        ui.selectable_value(&mut self.track, Some(track.clone()), track);
                    }
                });
            ui.add_space(4.);
            if ui
                .add_enabled_ui(service.is_configured(), |ui| {
                    look::button(
                        ui,
                        L::get("x.analyse_my_data"),
                        look::RED,
                        egui::Color32::WHITE,
                    )
                })
                .inner
                .clicked()
            {
                let store = store.clone();
                let ai = service.clone();
                let track = self.track.clone();
                let context = profile.context("Jack");
                self.cancel = Arc::new(AtomicBool::new(false));
                let cancel = self.cancel.clone();
                let lang = L::lang();
                let (tx, rx) = mpsc::sync_channel(1);
                self.result = None;
                self.pending = Some(rx);
                std::thread::spawn(move || {
                    let _ = tx.send(crate::coaching_reports::direct(
                        &store,
                        &ai,
                        track.as_deref(),
                        &lang,
                        context.as_deref(),
                        &cancel,
                    ));
                });
            }
        });
        ui.add_space(4.);
        if self.pending.is_some() {
            ui.horizontal_wrapped(|ui| {
                ui.spinner();
                let status = match self.track.as_deref() {
                    Some(track) => L::get_args("ui.ai.analyzing_track", &[track.into()]),
                    None => L::get("ui.ai.analyzing_all"),
                };
                look::text(ui, status, 10., 0xcc);
                if ui.button(L::get("x.cancel")).clicked() {
                    self.cancel();
                }
            });
            ui.ctx()
                .request_repaint_after(std::time::Duration::from_millis(100));
        }
        // AiStatusText
        match &self.result {
            Some(Ok(report)) => {
                look::colored(ui, L::get("ui.ai.analysis_complete"), 10., look::TEAL);
                egui::ScrollArea::vertical()
                    .id_salt("direct_report")
                    .max_height(155.)
                    .show(ui, |ui| {
                        look::text(ui, report, 11., 0xe0);
                    });
            }
            Some(Err(e)) => {
                look::colored(
                    ui,
                    L::get_args("ui.ai.analysis_error", &[e.as_str().into()]),
                    10.,
                    look::CORAL,
                );
            }
            None => {}
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn cancelled_analysis_cannot_replace_the_next_report() {
        let mut state = Analysis::default();
        let (tx, rx) = mpsc::sync_channel(1);
        state.pending = Some(rx);
        let flag = state.cancel.clone();
        assert!(state.busy());
        state.cancel();
        assert!(flag.load(Ordering::Acquire));
        assert!(!state.busy());
        assert!(tx.send(Ok("late reply".into())).is_err());
    }
}
