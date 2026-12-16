use crate::coaching_reports::{self, Backend};
use eframe::egui;
use pitcrew_services::{
    ai::AiChatService,
    api::PitCrewApiClient,
    phrases::{
        offline_coaching_service::{CoachingResult, OfflineCoachingService},
        L,
    },
    storage::LocalTelemetryStore,
};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc, OnceLock,
};

type Key = (i32, &'static str, String, String, String, bool);
pub(super) struct Debrief {
    store: Arc<LocalTelemetryStore>,
    ai: Arc<AiChatService>,
    api: Arc<PitCrewApiClient>,
    cancel: Arc<AtomicBool>,
    context: Arc<OnceLock<OfflineCoachingService<Backend>>>,
    pending: Option<(Key, mpsc::Receiver<CoachingResult>)>,
    shown: Option<(Key, CoachingResult)>,
}
impl Drop for Debrief {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}
impl Debrief {
    pub fn new(
        store: Arc<LocalTelemetryStore>,
        ai: Arc<AiChatService>,
        api: Arc<PitCrewApiClient>,
    ) -> Self {
        Self {
            store,
            ai,
            api,
            cancel: Default::default(),
            context: Default::default(),
            pending: None,
            shown: None,
        }
    }
    pub fn ui(&mut self, ui: &mut egui::Ui, id: i32, persona: &'static str) {
        self.with_ai(ui, id, persona, true);
    }
    pub(super) fn with_ai(&mut self, ui: &mut egui::Ui, id: i32, persona: &'static str, use_ai: bool) {
        let key = (
            id,
            persona,
            L::lang(),
            self.ai.provider(),
            self.ai.model(),
            use_ai && self.ai.is_configured(),
        );
        if let Some((job, rx)) = self.pending.as_ref() {
            match rx.try_recv() {
                Ok(result) => {
                    self.shown = Some((job.clone(), result));
                    self.pending = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => self.pending = None,
                Err(mpsc::TryRecvError::Empty) => {}
            }
        }
        if let Some((_, report)) = self.shown.as_ref().filter(|(old, _)| old == &key) {
            if persona == "Fred" {
                crate::broadcast::dialogue(ui, &report.text, true);
            } else {
                super::style::wrapped(ui, super::style::text(&report.text, 11., false, super::style::white(0xD8)));
            }
            if (use_ai && self.ai.is_configured()) || report.source == "error" {
                if ui.button(L::get("x.refresh")).clicked() {
                    self.shown = None;
                }
            }
            return;
        }
        // The C# shows this line while the coach goes through the session (LoadLocalCoachDataAsync).
        super::style::wrapped(ui, super::style::text(L::get("ui.local.report_making"), 11., false, super::style::white(0xD8)));
        ui.ctx().request_repaint_after(std::time::Duration::from_millis(250));
        if self.pending.is_some() {
            return;
        }
        let context = self.context.clone();
        let store = self.store.clone();
        let ai = self.ai.clone();
        let api = self.api.clone();
        let cancel = self.cancel.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        std::thread::spawn(move || {
            let svc = context.get_or_init(|| coaching_reports::service(store, ai, api, cancel));
            let _ = tx.send(svc.report(i64::from(id), persona, use_ai));
        });
        self.pending = Some((key, rx));
    }
}
