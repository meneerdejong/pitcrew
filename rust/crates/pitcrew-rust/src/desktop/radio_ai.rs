//! Open-ended radio questions go to the profile's explicitly configured provider.
//! The recording worker samples live facts and keeps polling while the reply is generated.
mod calm;
mod races;
use crate::drive::Drive;
use pitcrew_core::{coaching::TalkBack, strategy::StrategySnapshot};
use pitcrew_services::{
    ai::{AiChatService, AiModelCatalog, CoachLine, CoachLive, CoachTools, FieldCar, SpokenLineCheck},
    api::PitCrewApiClient,
    joins::{analysis_users::StoreAnalysis, texts::AppTexts},
    phrases::L,
    storage::LocalTelemetryStore,
};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc, Arc,
};
use std::time::{Duration, Instant};
pub(super) type Reply = mpsc::SyncSender<Option<(String, String)>>;

#[derive(Default)]
pub(crate) struct Live {
    pub session: i32,
    pub strategy: Option<StrategySnapshot>,
    pub field: Vec<FieldCar>,
    pub lines: Vec<CoachLine>,
    pub gaps: Vec<(String, String, f32)>,
}
impl CoachLive for Live {
    fn session_id(&self) -> i32 {
        self.session
    }
    fn strategy(&self) -> Option<StrategySnapshot> {
        self.strategy.clone()
    }
    fn field(&self) -> Vec<FieldCar> {
        self.field.clone()
    }
    fn gap_between(&self, a: &str, b: &str) -> Option<f32> {
        self.gaps
            .iter()
            .find(|(front, back, _)| front == a && back == b)
            .map(|g| g.2)
    }
    fn recent_lines(&self) -> Vec<CoachLine> {
        self.lines.clone()
    }
}
struct Pending {
    session: i32,
    language: String,
    started: Instant,
    cancel: Arc<AtomicBool>,
    result: mpsc::Receiver<Option<(String, String)>>,
    reply: Option<Reply>,
}
impl Drop for Pending {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}
pub(super) struct RadioAi {
    service: Arc<AiChatService>,
    api: Arc<PitCrewApiClient>,
    store: Arc<LocalTelemetryStore>,
    reports: Arc<races::Reports>,
    pending: Option<Pending>,
}
impl RadioAi {
    pub fn new(
        service: Arc<AiChatService>,
        api: Arc<PitCrewApiClient>,
        store: Arc<LocalTelemetryStore>,
    ) -> Self {
        Self {
            service,
            api,
            store,
            reports: Default::default(),
            pending: None,
        }
    }
    pub fn connect_vision(
        &self,
        drive: &mut Drive<'_>,
        screenshots: Arc<crate::game_window::Screens>,
    ) {
        drive
            .engine_mut()
            .set_ai_services(self.service.clone(), screenshots);
    }
    pub fn question(
        &mut self,
        mut drive: Option<&mut Drive<'_>>,
        query: String,
        lang: String,
        session: i32,
        reply: Option<Reply>,
    ) {
        let in_session = drive.as_ref().map_or(0, |d| d.session_id()) == session;
        if !in_session {
            return;
        }
        let configured = self.service.talk_back_ai() && self.service.is_configured();
        let request = TalkBack::understand(&query, &lang);
        let in_car = drive
            .as_mut()
            .is_some_and(|d| d.engine_mut().in_car_for_talk_back());
        let named = if configured {
            match &request {
                Some(r)
                    if r.for_carlo()
                        && (matches!(r.coach.as_str(), "Jack" | "Fred") || !in_car) =>
                {
                    Some(if r.coach.is_empty() {
                        "Carlo"
                    } else {
                        r.coach.as_str()
                    })
                }
                None => TalkBack::ai_question(&query, &lang),
                _ => None,
            }
        } else {
            None
        };
        let Some(named) = named else {
            let response = drive.and_then(|d| d.driver_request(&query, &lang));
            if let Some(tx) = reply {
                let _ = tx.send(response);
            }
            return;
        };
        if self.pending.is_some() {
            return;
        }
        let coach = if let Some(d) = drive.as_mut() {
            let last = d.latest_message().map(|m| m.0).unwrap_or_default();
            d.engine_mut().answerer_for(named, &last)
        } else {
            let wanted = if named.is_empty() { "Jack" } else { named };
            [wanted, "Jack", "Carlo", "Fred"]
                .into_iter()
                .find(|name| {
                    matches!(*name, "Jack" | "Carlo" | "Fred")
                        && self
                            .store
                            .get_coach_setting(&format!("ui_{}_enabled", name.to_lowercase()))
                            .ok()
                            .flatten()
                            .is_none_or(|v| !v.eq_ignore_ascii_case("false"))
                })
                .unwrap_or("")
                .into()
        };
        if coach.is_empty() {
            return;
        }
        if AiModelCatalog::is_cli(&self.service.provider()) {
            if let Some(d) = drive.as_mut() {
                d.engine_mut().say_talk_line(&coach, "talk_ai_wait");
            }
        }
        let live = drive.map(|d| Arc::new(d.ai_snapshot()) as Arc<dyn CoachLive>);
        let (tx, rx) = mpsc::sync_channel(1);
        let cancel = Arc::new(AtomicBool::new(false));
        self.pending = Some(Pending {
            session,
            language: lang.clone(),
            started: Instant::now(),
            cancel: cancel.clone(),
            result: rx,
            reply,
        });
        let service = self.service.clone();
        let api = self.api.clone();
        let store = self.store.clone();
        let reports = self.reports.clone();
        std::thread::spawn(move || {
            let answer = (|| {
                let context = reports.get(&api, &coach, &query, &lang, &cancel);
                let analysis = Arc::new(StoreAnalysis::new(store.clone()));
                let tools = CoachTools::new(
                    store,
                    live,
                    analysis.clone(),
                    analysis,
                    Arc::new(AppTexts),
                    None,
                );
                let prompt = format!(
                    "{}\n\n{}",
                    L::get_args("chat.radio_question", &[query.as_str().into()]),
                    AiChatService::language_instruction(&lang)
                );
                let response = service
                    .chat_with_tools(
                        &coach,
                        &prompt,
                        &tools.tools_for(&coach, session),
                        160,
                        Some(&lang),
                        context.as_deref(),
                        true,
                        Some(&cancel),
                        false,
                    )
                    .ok()?;
                if response.failed {
                    return None;
                }
                let line = TalkBack::first_sentences(&response.text, 2);
                (!line.is_empty() && SpokenLineCheck::in_language(&line, Some(&lang)))
                    .then_some((coach, line))
            })();
            let _ = tx.send(answer);
        });
    }
    pub fn poll(&mut self, session: i32) -> Option<(String, String, Option<Reply>)> {
        let job = self.pending.as_ref()?;
        if job.session != session
            || job.language != L::lang()
            || job.started.elapsed() >= Duration::from_secs(45)
            || !self.service.talk_back_ai()
            || !self.service.is_configured()
        {
            self.pending = None;
            return None;
        }
        let result = match job.result.try_recv() {
            Ok(r) => r,
            Err(mpsc::TryRecvError::Disconnected) => None,
            Err(mpsc::TryRecvError::Empty) => return None,
        };
        let mut job = self.pending.take()?;
        let (who, line) = result?;
        Some((who, line, job.reply.take()))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        io::{BufRead, BufReader, Read, Write},
        net::TcpListener,
        thread,
    };

    #[test]
    fn local_provider_answers_a_radio_question_without_writing_to_persona_history() {
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(dir.path().to_str()));
        let api = Arc::new(PitCrewApiClient::new());
        assert!(!api.is_logged_in());
        let port = TcpListener::bind("127.0.0.1:0").unwrap();
        let endpoint = format!("http://{}", port.local_addr().unwrap());
        port.set_nonblocking(true).unwrap();
        let http = thread::spawn(move || {
            let start = Instant::now();
            let (mut socket, _) = loop {
                match port.accept() {
                    Ok(pair) => break pair,
                    Err(e)
                        if e.kind() == std::io::ErrorKind::WouldBlock
                            && start.elapsed() < Duration::from_secs(8) =>
                    {
                        thread::sleep(Duration::from_millis(10))
                    }
                    Err(e) => panic!("{e}"),
                }
            };
            socket.set_nonblocking(false).unwrap();
            socket
                .set_read_timeout(Some(Duration::from_secs(4)))
                .unwrap();
            let mut reader = BufReader::new(&socket);
            let mut first = String::new();
            reader.read_line(&mut first).unwrap();
            assert!(first.starts_with("POST /api/chat "));
            let mut size = None;
            for _ in 0..64 {
                let mut line = String::new();
                reader.read_line(&mut line).unwrap();
                if line.trim().is_empty() {
                    break;
                }
                if let Some((name, value)) = line.split_once(':') {
                    if name.eq_ignore_ascii_case("Content-Length") {
                        size = value.trim().parse::<usize>().ok();
                    }
                }
            }
            let mut body = vec![0; size.filter(|s| *s <= 1024 * 1024).unwrap()];
            reader.read_exact(&mut body).unwrap();
            let request: serde_json::Value = serde_json::from_slice(&body).unwrap();
            assert!(request["tools"]
                .as_array()
                .is_some_and(|tools| !tools.is_empty()));
            let response=serde_json::json!({"model":"fixture","done":true,"message":{"role":"assistant","content":"Keep the steering smooth. Apply steady throttle. Look towards the exit."}}).to_string();
            write!(socket,"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",response.len(),response).unwrap();
        });
        let service = Arc::new(AiChatService::new());
        service.configure(
            "ollama",
            None,
            Some(&endpoint),
            Some("fixture"),
            Some("fixture"),
        );
        let mut radio = RadioAi::new(service.clone(), api, store);
        let lang = L::lang();
        radio.question(None, "Jack, what makes a car stable?".into(), lang, 0, None);
        assert!(
            radio.pending.is_some(),
            "free question did not start a provider request"
        );
        let start = Instant::now();
        let answer = loop {
            if let Some((coach, line, _)) = radio.poll(0) {
                break (coach, line);
            }
            assert!(
                radio.pending.is_some() && start.elapsed() < Duration::from_secs(10),
                "radio request did not answer"
            );
            thread::sleep(Duration::from_millis(10));
        };
        http.join().unwrap();
        assert_eq!(
            answer,
            (
                "Jack".into(),
                "Keep the steering smooth. Apply steady throttle.".into()
            )
        );
        assert!(service.history("Jack").is_empty());
    }
}
