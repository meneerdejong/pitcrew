use super::*;
use eframe::egui;
use pitcrew_services::audio::Speech;
use std::{thread::JoinHandle, time::Instant};
enum JobResult {
    Voices(Voices),
    Connection(String),
    Preview(Vec<(&'static str, Vec<u8>)>),
}
pub struct Form {
    profile: PathBuf,
    offline: bool,
    service: Arc<AiChatService>,
    speech: Option<Arc<Speech>>,
    config: Config,
    applied: Config,
    // Preserve the key during URL edits without forwarding it to a new origin.
    custom_credential: Option<(url::Origin, String)>,
    edited: Option<Instant>,
    status: String,
    choices: Voices,
    discover: bool,
    job: Option<(Arc<AtomicBool>, JoinHandle<Result<JobResult, String>>)>,
}
impl Form {
    pub fn new(service: Arc<AiChatService>, profile: PathBuf, speech: Option<Arc<Speech>>) -> Self {
        let config = Config::load(&service);
        let mut f = Self {
            profile,
            offline: std::env::var_os("PITCREW_OFFLINE").is_some(),
            service,
            speech,
            applied: config.clone(),
            custom_credential: Self::credential(&config),
            config,
            edited: None,
            status: String::new(),
            choices: vec![],
            discover: true,
            job: None,
        };
        f.activate();
        f
    }
    fn credential(config: &Config) -> Option<(url::Origin, String)> {
        if config.custom_key.is_empty() {
            return None;
        }
        Some((config.custom_url()?.origin(), config.custom_key.clone()))
    }
    fn activate(&mut self) {
        if let Some(s) = &self.speech {
            let provider = if !self.offline
                && matches!(self.config.provider.as_str(), "elevenlabs" | "customapi")
            {
                Provider::new(self.config.clone(), &self.profile)
                    .ok()
                    .filter(|v| COACHES.iter().any(|c| v.key(c).is_some()))
            } else {
                None
            };
            s.set_external(provider.map(|v| v as Arc<dyn ExternalVoice>));
        }
    }
    fn stop_job(&mut self) {
        if let Some((c, t)) = self.job.take() {
            c.store(true, Ordering::Release);
            let _ = t.join();
        }
    }
    fn persist(&mut self) {
        self.edited = None;
        self.config.normalize();
        if self.config == self.applied {
            return;
        }
        self.stop_job();
        match self
            .config
            .save(&self.service, &self.profile.join("ai-settings.json"))
        {
            Ok(()) => {
                self.status = match self.config.provider.as_str() {
                    "elevenlabs" if self.config.eleven_key.is_empty() => String::new(),
                    "elevenlabs" => self
                        .config
                        .eleven
                        .iter()
                        .zip(&self.applied.eleven)
                        .position(|(new, old)| new != old)
                        .map(|index| {
                            L::get_args("ui.coach.elevenlabs_voice_saved", &[COACHES[index].into()])
                        })
                        .unwrap_or_else(|| L::get("ui.coach.saved_local")),
                    "customapi" => L::get("ui.coach.customapi_saved"),
                    _ => L::get("ui.coach.saved_local"),
                };
                self.applied = self.config.clone();
                self.activate();
            }
            Err(e) => self.status = e,
        }
    }
    pub fn tick(&mut self) {
        if self
            .edited
            .is_some_and(|t| t.elapsed() >= Duration::from_millis(650))
        {
            self.persist();
        }
        if self.job.as_ref().is_some_and(|(_, job)| job.is_finished()) {
            let (_, job) = self.job.take().unwrap();
            self.status = match job.join() {
                Ok(Ok(JobResult::Voices(v))) => {
                    self.choices = v;
                    if self.choices.is_empty() {
                        if self.config.provider == "elevenlabs" {
                            L::get("ui.coach.elevenlabs_no_voices")
                        } else {
                            // Discovery is optional on OpenAI-compatible servers.
                            String::new()
                        }
                    } else {
                        L::get_args("ui.coach.elevenlabs_loaded", &[self.choices.len().into()])
                    }
                }
                Ok(Ok(JobResult::Connection(message))) => format!("✅ {message}"),
                Ok(Ok(JobResult::Preview(lines))) => {
                    if let Some(s) = &self.speech {
                        for (coach, wav) in lines {
                            s.preview_audio(coach, wav);
                        }
                    }
                    L::get("ui.coach.customapi_test_success")
                }
                Ok(Err(e)) => format!("⚠ {e}"),
                Err(_) => L::get("tts.no_audio_received"),
            };
        }
    }
    fn run(
        &mut self,
        progress: &str,
        job: impl FnOnce(Arc<Provider>, &AtomicBool) -> Result<JobResult, String> + Send + 'static,
    ) {
        if self.offline || self.job.is_some() {
            return;
        }
        self.persist();
        if self.config != self.applied {
            return;
        }
        let provider = match Provider::new(self.config.clone(), &self.profile) {
            Ok(v) => v,
            Err(e) => {
                self.status = e;
                return;
            }
        };
        // An explicit test takes precedence over a queued background refresh.
        self.discover = false;
        self.status = L::get(progress);
        let cancel = Arc::new(AtomicBool::new(false));
        let c = cancel.clone();
        self.job = Some((cancel, std::thread::spawn(move || job(provider, &c))));
    }
    fn load_voices(&mut self, manual: bool) {
        self.discover = false;
        let eleven = self.config.provider == "elevenlabs";
        if self.config.discovery_url(&eleven_base()).is_none() {
            if manual {
                self.status = L::get(if eleven {
                    "ui.coach.elevenlabs_no_voices"
                } else {
                    "tts.api_url_not_configured"
                });
            }
            return;
        }
        let loading = if eleven {
            "ui.coach.elevenlabs_loading"
        } else {
            "ui.dashboard.loading"
        };
        self.run(loading, move |p, c| match p.voices(c) {
            Ok(voices) => Ok(JobResult::Voices(voices)),
            Err(_) if !manual => Ok(JobResult::Voices(vec![])),
            Err(error) => Err(error),
        });
    }

    fn edited(&mut self, before: &Config) {
        if self.config.custom_key != before.custom_key || self.custom_credential.is_none() {
            self.custom_credential = Self::credential(&self.config);
        } else if self.config.endpoint != before.endpoint
            || self.config.preset != before.preset
            || self.config.model != before.model
        {
            // A preset can change the origin even if the URL field looks unchanged.
            // Reverting a partial URL restores the original key on the same origin.
            let origin = self.config.custom_url().map(|url| url.origin());
            if let Some((bound, key)) = &self.custom_credential {
                self.config.custom_key = if origin.as_ref() == Some(bound) {
                    key.clone()
                } else {
                    String::new()
                };
            }
        }
        // Discard pending results on the first keystroke. A previous endpoint or
        // key must never populate the current list during the autosave delay.
        if self.job.is_some() {
            self.stop_job();
            self.discover |= self.choices.is_empty();
        }
        if self.config.discovery_changed(before) {
            self.choices.clear();
            self.discover = true;
        }
        self.status.clear();
        self.edited = Some(Instant::now());
    }

    pub fn ui(&mut self, ui: &mut egui::Ui) {
        self.tick();
        if self.offline {
            if self.config.provider != "piper" {
                ui.label(L::get("ui.voicelab.community_offline"));
            }
        } else if self.discover
            && self.edited.is_none()
            && self.job.is_none()
            && self.applied == self.config
        {
            self.load_voices(false);
        }
        if self.job.is_some() {
            ui.horizontal(|ui| {
                ui.spinner();
                if ui.button(L::get("x.cancel")).clicked() {
                    self.stop_job();
                    self.status.clear();
                }
            });
        }
        let before = self.config.clone();
        ui.horizontal_wrapped(|ui| {
            for (id, label) in [
                ("piper", L::get("x.piper_local")),
                ("elevenlabs", "ElevenLabs".into()),
                ("customapi", L::get("x.custom_api")),
            ] {
                ui.selectable_value(&mut self.config.provider, id.into(), label);
            }
        });
        if self.config.provider != "piper" {
            let eleven = self.config.provider == "elevenlabs";
            if !eleven {
                ui.horizontal_wrapped(|ui| {
                    ui.label(L::get("x.preset"));
                    for (id, key) in [
                        ("huggingface", "x.huggingface_inference_api"),
                        ("openai", "x.openai_compatible"),
                        ("custom", "x.manual_2"),
                    ] {
                        ui.selectable_value(&mut self.config.preset, id.into(), L::get(key));
                    }
                });
                if before.preset != self.config.preset {
                    self.config.preset_changed();
                }
                ui.label(L::get("ui.tts.api_url"));
                ui.add(
                    egui::TextEdit::singleline(&mut self.config.endpoint)
                        .desired_width(ui.available_width()),
                );
                ui.label(L::get("x.model"));
                ui.add(
                    egui::TextEdit::singleline(&mut self.config.model)
                        .desired_width(ui.available_width())
                        .hint_text(L::get("x.e_g_humeai_tada_3b_ml")),
                );
            }
            ui.label(L::get(if eleven {
                "x.elevenlabs_api_key"
            } else {
                "x.api_key_2"
            }));
            let key = if eleven {
                &mut self.config.eleven_key
            } else {
                &mut self.config.custom_key
            };
            ui.add(
                egui::TextEdit::singleline(key)
                    .password(true)
                    .desired_width(ui.available_width()),
            );
            ui.label(L::get(if eleven {
                "x.elevenlabs_voice"
            } else {
                "x.voice_speaker_optional_per_coach"
            }));
            let can_list = eleven || self.config.preset == "openai";
            let voices = if eleven {
                &mut self.config.eleven
            } else {
                &mut self.config.custom
            };
            for (i, coach) in COACHES.iter().enumerate() {
                ui.horizontal_wrapped(|ui| {
                    ui.label(*coach);
                    let mut field = egui::TextEdit::singleline(&mut voices[i])
                        .desired_width(if can_list { 112. } else { ui.available_width() });
                    if !eleven {
                        field = field.hint_text(L::get("x.e_g_alloy_speaker_01_etc"));
                    }
                    ui.add(field);
                    if can_list {
                        let selected = self
                            .choices
                            .iter()
                            .find(|row| row.0 == voices[i])
                            .map_or("—", |row| row.1.as_str());
                        let menu = egui::ComboBox::from_id_salt(("provider-voice", eleven, i))
                            .selected_text(selected)
                            .width(115.)
                            .truncate()
                            .show_ui(ui, |ui| {
                                ui.selectable_value(&mut voices[i], String::new(), "—");
                                for (id, label) in &self.choices {
                                    ui.selectable_value(&mut voices[i], id.clone(), label);
                                }
                            });
                        if menu.response.clicked() && self.choices.is_empty() && self.job.is_none()
                        {
                            self.discover = true;
                        }
                    }
                });
            }
            if self.config != before {
                self.edited(&before);
            }
            ui.horizontal_wrapped(|ui| {
                let idle = self.job.is_none() && !self.offline;
                if can_list
                    && ui
                        .add_enabled(idle, egui::Button::new(L::get("x.refresh_2")))
                        .clicked()
                {
                    self.load_voices(true);
                }
                if ui
                    .add_enabled(idle, egui::Button::new(L::get("x.test_connection")))
                    .clicked()
                {
                    let progress = if eleven {
                        "ui.coach.elevenlabs_test"
                    } else {
                        "ui.coach.customapi_test_conn"
                    };
                    self.run(progress, |p, c| {
                        p.test_connection(c).map(JobResult::Connection)
                    });
                }
                if ui
                    .add_enabled(
                        idle && self.speech.is_some(),
                        egui::Button::new(L::get("x.test_voice")),
                    )
                    .clicked()
                {
                    let lines = COACHES.map(|name| {
                        (
                            name,
                            pitcrew_services::audio::routing::voice(name).0,
                            L::get(&format!("ui.voice.test_{}", name.to_lowercase())),
                        )
                    });
                    let progress = if eleven {
                        "ui.coach.elevenlabs_test"
                    } else {
                        "ui.coach.customapi_test"
                    };
                    self.run(progress, move |p, c| {
                        let mut result = vec![];
                        for (coach, speed, line) in lines {
                            result.push((
                                coach,
                                p.render(&line, coach, speed, c)
                                    .map_err(|e| format!("{coach} · {e}"))?,
                            ));
                        }
                        Ok(JobResult::Preview(result))
                    });
                }
            });
        }
        if self.config.provider == "piper" && self.config != before {
            self.edited(&before);
        }
        if self.edited.is_some()
            || self.job.is_some()
            || (self.discover && self.config == self.applied && !self.offline)
        {
            ui.ctx().request_repaint_after(Duration::from_millis(100));
        }
        if !self.status.is_empty() {
            ui.label(&self.status);
        }
    }
}
impl Drop for Form {
    fn drop(&mut self) {
        self.stop_job();
        if self.edited.is_some() {
            self.config.normalize();
            let _ = self
                .config
                .save(&self.service, &self.profile.join("ai-settings.json"));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;

    fn draw(form: &mut Form, ctx: &egui::Context) {
        let _ = ctx.run(Default::default(), |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| form.ui(ui));
        });
    }

    fn complete(form: &mut Form) {
        let end = Instant::now() + Duration::from_secs(3);
        while form.job.is_some() && Instant::now() < end {
            form.tick();
            std::thread::sleep(Duration::from_millis(5));
        }
        assert!(form.job.is_none());
    }

    #[test]
    fn editing_the_server_never_forwards_a_previous_servers_key_and_reverting_restores_it() {
        let dir = tempfile::tempdir().unwrap();
        let original = TestServer::start();
        let second = TestServer::start();
        let service = Arc::new(AiChatService::new());
        service.set_tts_provider("customapi");
        service.set_custom_tts_preset("openai");
        service.set_custom_tts_api_url(&original.url());
        service.set_custom_tts_api_key("old-fixture");
        let mut form = Form::new(service, dir.path().to_path_buf(), None);
        form.offline = false;
        let before = form.config.clone();
        form.config.endpoint.clear();
        form.edited(&before);
        assert!(form.config.custom_key.is_empty());
        let before = form.config.clone();
        form.config.endpoint = second.url();
        form.edited(&before);
        second.push(200, r#"["voice"]"#);
        form.load_voices(false);
        complete(&mut form);
        let req = second.take();
        assert_eq!(req.len(), 1);
        assert_eq!(req[0].header("authorization"), None);
        let before = form.config.clone();
        form.config.endpoint = format!("{}/custom", original.url());
        form.edited(&before);
        assert_eq!(form.config.custom_key, "old-fixture");
        assert!(original.take().is_empty());
    }

    #[test]
    fn opening_the_form_and_changing_credentials_loads_one_current_list_and_preserves_coach_edits()
    {
        let dir = tempfile::tempdir().unwrap();
        let server = TestServer::start();
        let service = Arc::new(AiChatService::new());
        service.set_tts_provider("customapi");
        service.set_custom_tts_preset("openai");
        service.set_custom_tts_api_url(&server.url());
        let mut form = Form::new(service.clone(), dir.path().to_path_buf(), None);
        let ctx = egui::Context::default();
        form.offline = true;
        draw(&mut form, &ctx);
        assert!(form.job.is_none() && server.take().is_empty());
        form.offline = false;
        server.push(200, r#"{"data":["Adam","alpha"," Adam "]}"#);
        draw(&mut form, &ctx);
        complete(&mut form);
        draw(&mut form, &ctx);
        assert_eq!(form.choices.len(), 2);
        assert_eq!(server.take().len(), 1);

        // A previous response may have finished, but a new key invalidates it
        // before tick can install it.
        form.job = Some((
            Arc::new(AtomicBool::new(false)),
            std::thread::spawn(|| Ok(JobResult::Voices(vec![("old".into(), "Old".into())]))),
        ));
        let before = form.config.clone();
        form.config.custom_key = "new-fixture".into();
        form.edited(&before);
        assert!(form.job.is_none() && form.choices.is_empty());
        draw(&mut form, &ctx);
        assert!(server.take().is_empty());
        form.edited = Some(Instant::now() - Duration::from_secs(1));
        server.push(200, r#"{"voices":[{"id":"new"}]}"#);
        draw(&mut form, &ctx);
        complete(&mut form);
        assert_eq!(form.choices[0].0, "new");
        let req = server.take();
        assert_eq!(req.len(), 1);
        assert_eq!(req[0].header("authorization"), Some("Bearer new-fixture"));

        let before = form.config.clone();
        form.config.custom[2] = " new ".into();
        form.edited(&before);
        form.persist();
        assert_eq!(
            service.custom_tts_voices(),
            vec![("Fred".into(), "new".into())]
        );
        assert_eq!(form.config.voice("Jack"), "new");
        assert!(!form.discover);
        assert!(server.take().is_empty());
    }
}
