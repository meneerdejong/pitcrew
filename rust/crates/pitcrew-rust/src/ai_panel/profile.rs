//! MainWindow.TrainChatbot_Click prepares local summaries. Chat and direct
//! analysis requests can use the appropriate coach's summary.
use super::{egui, look, AppTexts, Arc, LocalTelemetryStore, RaceDataSummarizer, Rc, L};
use std::thread::JoinHandle;

pub(super) const COACHES: [&str; 3] = ["Jack", "Carlo", "Fred"];
type Summaries = [String; 3];

#[derive(Default)]
pub(super) struct Profile {
    source: Option<(String, i32)>,
    task: Option<JoinHandle<Summaries>>,
    summaries: Option<Summaries>,
    error: Option<&'static str>,
}

impl Profile {
    fn start(&mut self, store: Arc<LocalTelemetryStore>, configured: bool) {
        let records = store.total_records();
        self.error = if records == 0 {
            Some("ui.ai.no_data_train")
        } else if !configured {
            Some("ui.ai.select_provider")
        } else {
            None
        };
        if self.error.is_some() || self.task.is_some() {
            return;
        }
        self.source = Some((L::lang(), records));
        self.summaries = None;
        self.task = Some(std::thread::spawn(move || {
            let summary = RaceDataSummarizer::new(store, Rc::new(AppTexts));
            COACHES.map(|name| summary.get_persona_context(name))
        }));
    }

    fn poll(&mut self, language: &str, records: i32) {
        if self.task.as_ref().is_some_and(JoinHandle::is_finished) {
            self.summaries = self
                .task
                .take()
                .unwrap()
                .join()
                .ok()
                .filter(|context| context.iter().all(|text| !text.trim().is_empty()));
            if self.summaries.is_none() {
                self.error = Some("ui.ai.analysis_failed");
            }
        }
        // Never reuse a snapshot in a different language or after new telemetry.
        if self.task.is_none()
            && self
                .source
                .as_ref()
                .is_some_and(|(lang, n)| lang != language || *n != records)
        {
            *self = Self::default();
        }
    }

    pub(super) fn context(&self, persona: &str) -> Option<String> {
        let index = COACHES.iter().position(|name| *name == persona)?;
        Some(self.summaries.as_ref()?[index].clone())
    }

    pub(super) fn refresh(&mut self, store: &LocalTelemetryStore) {
        if self.source.is_some() {
            self.poll(&L::lang(), store.total_records());
        }
    }

    pub(super) fn ui(
        &mut self,
        ui: &mut egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        configured: bool,
    ) {
        ui.add_space(8.);
        if ui
            .add_enabled_ui(self.task.is_none(), |ui| {
                look::button(
                    ui,
                    L::get("x.load_driving_profile"),
                    look::RED,
                    egui::Color32::WHITE,
                )
            })
            .inner
            .clicked()
        {
            self.start(store.clone(), configured);
        }
        if let Some(key) = self.error {
            look::colored(ui, L::get(key), 10., look::CORAL);
        } else if let Some(data) = &self.summaries {
            let lines = data
                .iter()
                .map(|text| text.split('\n').count())
                .sum::<usize>() as i32;
            look::colored(
                ui,
                L::get_args("ui.ai.profile_ready", &[lines.into()]),
                10.,
                look::TEAL,
            )
            .on_hover_text(L::get("ui.ai.profile_loaded"));
        } else if let Some((_, records)) = &self.source {
            look::text(
                ui,
                L::get_args("ui.ai.building_profile", &[(*records).into()]),
                10.,
                0xcc,
            );
            ui.ctx()
                .request_repaint_after(std::time::Duration::from_millis(100));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn empty_profile_never_starts_a_worker() {
        let mut profile = Profile::default();
        profile.start(Arc::new(LocalTelemetryStore::new()), true);
        assert!(profile.task.is_none());
        assert_eq!(profile.error, Some("ui.ai.no_data_train"));
    }

    #[test]
    fn summaries_are_per_coach_language_and_recording() {
        for (language, records) in [("de", 10), ("nl", 11)] {
            let mut profile = Profile {
                source: Some(("nl".into(), 10)),
                summaries: Some(["driving".into(), "setup".into(), "commentary".into()]),
                ..Default::default()
            };
            profile.poll("nl", 10);
            assert_eq!(profile.context("Carlo").as_deref(), Some("setup"));
            assert_eq!(profile.context("Fred").as_deref(), Some("commentary"));
            assert!(profile.context("Ed").is_none());
            profile.poll(language, records);
            assert!(profile.context("Jack").is_none());
        }
    }
}
