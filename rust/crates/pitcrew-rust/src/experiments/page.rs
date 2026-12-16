use super::*;
use eframe::egui;
use pitcrew_services::api::{wire::escape_data_string as escape, PitCrewApiClient};
use std::sync::mpsc;
use std::time::{Duration, Instant};

const ORDERING: &str = "strict-driven-at-seconds-v1";
enum Reply {
    Week(Option<Value>),
    Result(Value, Option<Status>, Option<Value>),
}
#[derive(Default)]
pub struct Page {
    cancelled: Arc<std::sync::atomic::AtomicBool>,
    job: Option<mpsc::Receiver<Reply>>,
    lang: String,
    retry: Option<Instant>,
    refresh: bool,
    started: bool,
    who: Option<String>,
}
fn current(lang: &str) -> String {
    format!("/api/experiment/current?lang={}", escape(lang))
}
fn decision(status: i32, body: &Value) -> Option<Status> {
    if (200..300).contains(&status) && body["accepted"].as_bool() == Some(true) {
        return Some(Status::Shared);
    }
    if matches!(body["reason"].as_str(), Some("older" | "same_time")) {
        return Some(Status::Conflict);
    }
    match body["error"].as_str() {
        Some(
            "the week is closed"
            | "not this week's experiment"
            | "not driven in the week of the experiment"
            | "not enough passes"
            | "difference is required"
            | "score is required",
        ) => Some(Status::Refused),
        _ => None,
    }
}
impl Drop for Page {
    fn drop(&mut self) {
        self.cancel();
    }
}
impl Page {
    pub fn cancel(&self) {
        self.cancelled
            .store(true, std::sync::atomic::Ordering::Release);
    }
    pub fn tick(&mut self, link: &Link, api: &Arc<PitCrewApiClient>, open: bool) {
        let mut state = link
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner);
        if self.who.is_none() {
            let who = api
                .username()
                .or_else(|| {
                    std::env::var("USERNAME")
                        .or_else(|_| std::env::var("USER"))
                        .ok()
                })
                .unwrap_or_default();
            state.who = who.clone();
            self.who = Some(who);
        }
        if let Some(rx) = &self.job {
            match rx.try_recv() {
                Ok(reply) => {
                    self.job = None;
                    state.sending = false;
                    match reply {
                        Reply::Week(Some(body)) if body.get("week").is_some() => {
                            let raw = &body["week"];
                            let w = week(raw);
                            let data = w.as_ref().map(|_| raw.to_string()).unwrap_or_default();
                            if let Err(e) = state.store.save_coach_setting(WEEK, &data) {
                                state.loading_error = Some(e.to_string());
                            }
                            state.set_week(w);
                        }
                        Reply::Result(payload, status, summary) => {
                            if let Some(status) = status {
                                let mut rows = state.entries.clone();
                                if let Some(entry) = rows
                                    .iter_mut()
                                    .find(|e| e.payload == payload && e.status == Status::Pending)
                                {
                                    entry.status = status;
                                    let joined = state.joined.clone();
                                    let share = state.share;
                                    if state.persist(rows, joined, share) {
                                        if let Some(w) = state.week.as_mut().filter(|w| {
                                            Some(w.week_start.as_str())
                                                == payload["week_start"].as_str()
                                        }) {
                                            if summary.is_some() {
                                                w.summary = summary;
                                            }
                                        }
                                    }
                                }
                            } else {
                                self.retry = Some(Instant::now() + Duration::from_secs(120));
                            }
                        }
                        _ => {}
                    }
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.job = None;
                    state.sending = false;
                    self.retry = Some(Instant::now() + Duration::from_secs(120));
                }
                Err(mpsc::TryRecvError::Empty) => return,
            }
        }
        if state.week.as_ref().is_some_and(|w| !w.is_on(now())) {
            state.set_week(None);
            self.refresh = true;
        }
        if state.loading_error.is_some() || std::env::var_os("PITCREW_OFFLINE").is_some() {
            return;
        }
        let lang = L::lang();
        let online = api.is_logged_in();
        if (open || online) && (self.refresh || !self.started || self.lang != lang) {
            self.refresh = false;
            self.started = true;
            self.lang = lang.clone();
            let (tx, rx) = mpsc::sync_channel(1);
            self.job = Some(rx);
            let api = api.clone();
            std::thread::spawn(move || {
                let _ = tx.send(Reply::Week(api.get_json(&current(&lang))));
            });
            return;
        }
        if !online || !state.share || self.retry.is_some_and(|t| t > Instant::now()) {
            return;
        }
        let Some(entry) = state.entries.iter().find(|e| e.status == Status::Pending) else {
            return;
        };
        let payload = entry.payload.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        self.job = Some(rx);
        state.sending = true;
        let api = api.clone();
        let id = api.user_id();
        let cancelled = self.cancelled.clone();
        std::thread::spawn(move || {
            let flag = api.get_json(&current(&lang));
            let (mut status, mut summary) = (None, None);
            if flag.as_ref().and_then(|v| v["result_ordering"].as_str()) == Some(ORDERING)
                && id.is_some()
                && api.user_id() == id
                && !cancelled.load(std::sync::atomic::Ordering::Acquire)
            {
                let (code, body) =
                    api.post_json_with_status("/api/experiment/result-ordered", &payload);
                if let Some(body) = body {
                    status = decision(code, &body);
                    summary = body.get("summary").filter(|v| v.is_object()).cloned();
                }
            }
            let _ = tx.send(Reply::Result(payload, status, summary));
        });
    }
    /// The experiment of the week as the C# ExperimentCard on the Overview (MainWindow.Experiment.cs ShowExperimentCard): only
    /// once the server sent one. Heading and last day, title, question, steps, why (folded), join and share, then this
    /// driver's outcome or "waiting", and the group so far.
    pub fn ui(&mut self, ui: &mut egui::Ui, link: &Link, online: bool) {
        use crate::sessions::style::{self, argb, white, GOLD, LIGHT_BLUE, RED, TEAL};
        let mut state = link
            .lock()
            .unwrap_or_else(std::sync::PoisonError::into_inner);
        let Some(w) = state.week.clone().filter(|w| w.experiment.can_run() && w.is_on(now())) else { return };
        let frame = egui::Frame::new()
            .fill(argb(0x14E6_3946))
            .stroke(egui::Stroke::new(1.0_f32, argb(0x50E6_3946)))
            .corner_radius(8)
            .inner_margin(egui::Margin::symmetric(14, 10));
        frame.show(ui, |ui| {
            ui.set_min_width(ui.available_width());
            ui.horizontal(|ui| {
                style::label(ui, style::text(L::get("ui.experiment.heading"), 10., true, RED));
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    let until = fmt("ui.experiment.until", &[presentation::last_day(&w, L::culture())]);
                    style::label(ui, style::text(until, 10., false, white(0x80)));
                });
            });
            ui.add_space(4.);
            style::wrapped(ui, style::text(w.text("title"), 15., true, egui::Color32::WHITE));
            ui.add_space(2.);
            style::wrapped(ui, style::text(w.text("question"), 12., false, white(0xD0)));
            ui.add_space(6.);
            style::wrapped(ui, style::text(w.text("steps"), 11., false, white(0xA0)));
            ui.add_space(6.);
            egui::CollapsingHeader::new(style::text(L::get("ui.experiment.why"), 10., false, LIGHT_BLUE))
                .id_salt("experiment-why")
                .show(ui, |ui| {
                    style::wrapped(ui, style::text(w.text("why"), 11., false, white(0xC0)));
                });
            if state.loading_error.is_some() {
                style::wrapped(ui, style::text(L::get("ui.experiment.status.storage_error"), 11., false, GOLD));
                return;
            }
            let mut joined = state.joined == w.week_start;
            let mut share = state.share;
            ui.add_space(8.);
            ui.add_enabled_ui(!state.sending, |ui| {
                let mut changed = ui
                    .checkbox(&mut joined, style::text(L::get("ui.experiment.join"), 11., false, egui::Color32::WHITE))
                    .changed();
                if online {
                    ui.horizontal(|ui| {
                        ui.add_space(20.);
                        changed |= ui
                            .checkbox(&mut share, style::text(L::get("ui.experiment.share"), 10., false, white(0xC0)))
                            .changed();
                    });
                }
                if changed {
                    state.set_choice(joined, share);
                }
            });
            // This driver's outcome or the progress (ExperimentStatusText, #FFD93D).
            let mut status = Vec::new();
            if let Some(progress) = &state.progress {
                status.push(progress.text(&w));
            } else if let Some(entry) = state
                .entries
                .iter()
                .filter(|e| e.payload["week_start"] == w.week_start && e.payload["slug"] == w.experiment.slug)
                .max_by_key(|e| e.payload["driven_at"].as_str())
            {
                status.push(entry.display.as_ref().map_or_else(|| entry.text.clone(), |display| display.text(&w)));
                let key = match entry.status {
                    Status::Private => None,
                    Status::Shared => Some("ui.experiment.status.sent"),
                    Status::Conflict => Some("ui.experiment.status.conflict"),
                    Status::Refused => Some("ui.experiment.status.refused"),
                    Status::Pending if online => Some("ui.experiment.status.pending_safe"),
                    Status::Pending => Some("ui.experiment.status.not_sent_login"),
                };
                if let Some(key) = key {
                    status.push(L::get(key));
                }
            } else if joined {
                status.push(L::get("ui.experiment.status.waiting"));
            }
            status.retain(|s| !s.is_empty());
            if !status.is_empty() {
                ui.add_space(8.);
                style::wrapped(ui, style::text(status.join("\n"), 11., false, GOLD));
            }
            // The group so far, one line per game, the biggest first (ExperimentGroupText, #4ECDC4).
            let mut lines = Vec::new();
            let games = w.summary.as_ref().and_then(|v| v["games"].as_array());
            for g in games.into_iter().flatten().take(4) {
                let n = |key: &str| g[key].as_i64().unwrap_or(0).to_string();
                let name = g["game"].as_str().unwrap_or("").to_owned();
                let drivers = n("drivers");
                lines.push(match g["answer"].as_str().or(g["verdict"].as_str()) {
                    Some("too_few") => fmt("ui.experiment.group.too_few", &[name, drivers]),
                    Some("a_better" | "b_better") if w.experiment.variants.len() == 2 => {
                        let b = g["answer"] == "b_better" || g["verdict"] == "b_better";
                        fmt(
                            "ui.experiment.group.ahead",
                            &[
                                name,
                                w.label(&w.experiment.variants[usize::from(b)]).into(),
                                n(if b { "b_better" } else { "a_better" }),
                                drivers,
                            ],
                        )
                    }
                    Some("score") => fmt("ui.experiment.group.score", &[name, drivers, n("target_met")]),
                    _ => fmt("ui.experiment.group.unclear", &[name, drivers]),
                });
            }
            if lines.is_empty() {
                lines.push(L::get("ui.experiment.group.none"));
            }
            ui.add_space(4.);
            style::wrapped(ui, style::text(lines.join("\n"), 11., false, TEAL));
        });
        ui.add_space(12.);
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ambiguous_posts_never_mark_an_outcome_as_shared() {
        assert!(decision(200, &json!({})).is_none());
        assert!(decision(200, &json!({"accepted":true})) == Some(Status::Shared));
        assert!(decision(409, &json!({"reason":"older"})) == Some(Status::Conflict));
        assert!(decision(400, &json!({"error":"the week is closed"})) == Some(Status::Refused));
    }
    #[test]
    fn withdrawing_consent_clears_the_durable_queue() {
        let folder = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(folder.path().to_str()));
        let link = State::open(store.clone());
        let mut st = link.lock().unwrap();
        st.week = ExperimentWeek::from_json(&json!({"week_start":"2026-12-07","experiment":{}}));
        st.entries.push(Entry {
            payload: json!({"game":"AMS2"}),
            text: "".into(),
            display: None,
            status: Status::Pending,
        });
        st.set_choice(false, false);
        drop(st);
        let reopened = State::open(store);
        let st = reopened.lock().unwrap();
        assert!(!st.share);
        assert!(st.entries[0].status == Status::Private);
    }
}
