use crate::account::look;
use eframe::egui;
use pitcrew_services::{
    ai::{AiChatService, AiModelCatalog},
    phrases::L,
};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc,
};
use std::time::{Duration, Instant};

#[derive(Default)]
pub(super) struct Catalog {
    provider: String,
    choices: Vec<String>,
    result: Option<Result<Vec<String>, String>>,
    status: Option<(bool, bool)>,
    pending: Option<Pending>,
    checked: Option<Instant>,
}
struct Pending {
    cancel: Arc<AtomicBool>,
    response: mpsc::Receiver<(Result<Vec<String>, String>, Option<(bool, bool)>)>,
}
impl Drop for Pending {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}
impl Catalog {
    fn refresh(&mut self, service: &Arc<AiChatService>) {
        self.provider = service.provider();
        self.choices = AiModelCatalog::suggested_models(&self.provider)
            .iter()
            .map(|s| s.to_string())
            .collect();
        self.result = None;
        self.status = None;
        self.pending = None;
        self.checked = Some(Instant::now());
        if self.provider == "none"
            || (AiModelCatalog::list_needs_api_key(&self.provider) && !service.has_api_key())
        {
            return;
        }
        let service = service.clone();
        let provider = self.provider.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        let cancel = Arc::new(AtomicBool::new(false));
        let flag = cancel.clone();
        std::thread::spawn(move || {
            let state = service
                .cli_status(&provider, Some(&flag))
                .map(|s| (s.installed, s.logged_in));
            let models = service
                .fetch_models(Some(&provider), None, None, Some(&flag))
                .map_err(|e| e.to_string());
            let _ = tx.send((models, state));
        });
        self.pending = Some(Pending {
            cancel,
            response: rx,
        });
    }
    pub(super) fn invalidate(&mut self) {
        self.checked = None;
        self.pending = None;
    }
    pub(super) fn ui(
        &mut self,
        ui: &mut egui::Ui,
        service: &Arc<AiChatService>,
        model: &mut String,
    ) -> bool {
        let provider = service.provider();
        if self.provider != provider
            || self.checked.is_none()
            || (AiModelCatalog::is_cli(&provider)
                && self.pending.is_none()
                && self
                    .checked
                    .is_some_and(|t| t.elapsed() > Duration::from_secs(60)))
        {
            self.refresh(service);
        }
        let mut selected = false;
        if let Some(pending) = self.pending.as_ref() {
            match pending.response.try_recv() {
                Ok((result, status)) => {
                    if let Ok(choices) = &result {
                        if !choices.is_empty() {
                            self.choices = choices.clone();
                        }
                    }
                    self.result = Some(result);
                    self.status = status;
                    self.pending = None;
                }
                Err(mpsc::TryRecvError::Disconnected) => self.pending = None,
                Err(mpsc::TryRecvError::Empty) => {}
            }
        }
        // The C# AiModelRow: an editable model name, the provider's list and the refresh button.
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 4.;
            let width = (ui.available_width() - 64.).max(80.);
            selected |= ui.add(look::field(model).desired_width(width)).changed();
            if !self.choices.is_empty() {
                egui::ComboBox::from_id_salt("ai_model_catalog")
                    .selected_text("")
                    .width(20.)
                    .height(320.)
                    .show_ui(ui, |ui| {
                        for choice in &self.choices {
                            selected |= ui.selectable_value(model, choice.clone(), choice).changed();
                        }
                    })
                    .response
                    .on_hover_text(L::get("ui.ai.model_tip"));
            }
            if look::link(ui, "🔄", 12., look::TEAL)
                .on_hover_text(L::get("ui.ai.model_refresh_tip"))
                .clicked()
            {
                self.refresh(service);
            }
        });
        // AiModelStatusText (#50FFFFFF) and, for problems, AiModelWarningText in amber.
        let status = |ui: &mut egui::Ui, text: String| {
            look::text(ui, text, 9., 0x50);
        };
        let warning = |ui: &mut egui::Ui, text: String| {
            look::colored(ui, text, 9., look::YELLOW);
        };
        if self.pending.is_some() {
            ui.horizontal(|ui| {
                ui.spinner();
                status(
                    ui,
                    L::get(match provider.as_str() {
                        AiModelCatalog::CODEX => "ui.ai.codex_checking",
                        AiModelCatalog::ANTIGRAVITY => "ui.ai.antigravity_checking",
                        _ => "ui.ai.models_loading",
                    }),
                );
            });
        } else if AiModelCatalog::list_needs_api_key(&provider) && !service.has_api_key() {
            status(ui, L::get("ui.ai.models_need_key"));
        } else if let Some(result) = &self.result {
            match result {
                Ok(choices) if !choices.is_empty() => {
                    status(ui, L::get_args("ui.ai.models_loaded", &[choices.len().into()]));
                    if !model.is_empty() && !choices.iter().any(|name| name.eq_ignore_ascii_case(model)) {
                        warning(ui, L::get_args("ui.ai.model_unknown", &[model.as_str().into()]));
                    }
                }
                Err(error) => warning(ui, L::get_args("ui.ai.models_failed", &[error.as_str().into()])),
                _ => {}
            }
        }
        match self.status {
            Some((true, true)) if provider == AiModelCatalog::ANTIGRAVITY => {
                status(ui, L::get("ui.ai.antigravity_ready"));
            }
            Some((installed, _)) if provider == AiModelCatalog::ANTIGRAVITY => warning(
                ui,
                L::get(match (cfg!(windows), installed) {
                    (true, false) => "ui.ai.antigravity_not_installed",
                    (true, true) => "ui.ai.antigravity_not_logged_in",
                    (false, false) => "ui.ai.antigravity_linux_not_installed",
                    (false, true) => "ui.ai.antigravity_linux_not_logged_in",
                }),
            ),
            Some((true, true)) => status(ui, L::get("ui.ai.codex_ready")),
            Some((installed, _)) if cfg!(windows) => warning(
                ui,
                L::get(if installed {
                    "ui.ai.codex_not_logged_in"
                } else {
                    "ui.ai.codex_not_installed"
                }),
            ),
            Some((installed, _)) => {
                if !installed {
                    ui.monospace("npm install -g @openai/codex");
                }
                ui.monospace("codex login");
            }
            None => {}
        }
        ui.add_space(4.);
        selected
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        io::{BufRead, BufReader, Write},
        net::TcpListener,
    };
    #[test]
    fn antigravity_checks_installation_without_a_key_or_network() {
        let temp = tempfile::tempdir().unwrap();
        let service = Arc::new(AiChatService::new());
        service.set_antigravity_path(temp.path().join("missing-agy").to_str());
        service.configure(AiModelCatalog::ANTIGRAVITY, None, None, None, None);
        let mut catalog = Catalog::default();
        catalog.refresh(&service);
        let (models, status) = catalog
            .pending
            .take()
            .unwrap()
            .response
            .recv_timeout(Duration::from_secs(5))
            .unwrap();
        assert_eq!(status, Some((false, false)));
        assert!(models.unwrap().is_empty());
    }

    #[test]
    fn catalog_lists_the_selected_local_provider_and_requires_a_cloud_key() {
        let port = TcpListener::bind("127.0.0.1:0").unwrap();
        let endpoint = format!("http://{}", port.local_addr().unwrap());
        port.set_nonblocking(true).unwrap();
        let server = std::thread::spawn(move || {
            let at = Instant::now();
            let (mut client, _) = loop {
                match port.accept() {
                    Ok(pair) => break pair,
                    Err(e)
                        if e.kind() == std::io::ErrorKind::WouldBlock
                            && at.elapsed() < Duration::from_secs(5) =>
                    {
                        std::thread::sleep(Duration::from_millis(10))
                    }
                    Err(e) => panic!("{e}"),
                }
            };
            client.set_nonblocking(false).unwrap();
            client
                .set_read_timeout(Some(Duration::from_secs(2)))
                .unwrap();
            let mut reader = BufReader::new(&client);
            let mut first = String::new();
            reader.read_line(&mut first).unwrap();
            assert!(first.starts_with("GET /api/tags "));
            for _ in 0..64 {
                let mut header = String::new();
                reader.read_line(&mut header).unwrap();
                if header.trim().is_empty() {
                    break;
                }
            }
            let response = r#"{"models":[{"name":"fixture-one"},{"name":"fixture-two"}]}"#;
            write!(client,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
        });
        let mut catalog = Catalog::default();
        let service = Arc::new(AiChatService::new());
        service.configure("ollama", None, Some(&endpoint), Some("fixture"), None);
        catalog.refresh(&service);
        let (choices, status) = catalog
            .pending
            .take()
            .unwrap()
            .response
            .recv_timeout(Duration::from_secs(5))
            .unwrap();
        assert_eq!(choices.unwrap(), ["fixture-one", "fixture-two"]);
        assert_eq!(status, None);
        server.join().unwrap();
        service.configure("gemini", None, None, None, None);
        catalog.refresh(&service);
        assert!(catalog.pending.is_none());
        assert!(!catalog.choices.is_empty());
    }
}
