//! An online traffic quiz uses the chosen country's rules and the current UI language.
mod picture;
use super::style::{self, white, RED, TEAL, YELLOW};
use super::Api;
use eframe::egui::{self, Color32};
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use serde_json::Value;
use std::{
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc, Arc,
    },
    thread,
    time::{Duration, Instant},
};

fn text<'a>(v: &'a Value, key: &str) -> String {
    match &v[key] {
        Value::String(s) => s.clone(),
        Value::Number(n) => n.to_string(),
        _ => String::new(),
    }
}
fn number(v: &Value, key: &str) -> i32 {
    text(v, key).parse().unwrap_or_default()
}
fn list<'a>(v: &'a Value, key: &str) -> &'a [Value] {
    v[key].as_array().map(Vec::as_slice).unwrap_or_default()
}
fn label(code: &str, fallback: &str) -> String {
    let key = format!("ui.quiz.country_{}", code.to_ascii_lowercase());
    let name = L::get(&key);
    if name == key {
        fallback.into()
    } else {
        name
    }
}

#[derive(Default)]
struct Overview {
    countries: Vec<(String, String)>,
    stats: Option<Value>,
    board: Vec<Value>,
}
struct Run {
    session: i32,
    ids: Vec<i32>,
    index: usize,
    language: Option<String>,
    report_language: String,
}
struct Question {
    prompt: String,
    options: Vec<(String, String)>,
    image: String,
}
struct Answer {
    chosen: String,
    correct: String,
    explanation: String,
}
struct Score {
    correct: i32,
    total: i32,
    percentage: f64,
    passed: bool,
}
enum Reply {
    Overview(Overview),
    Run(Run),
    Question(Question),
    Answer(Answer),
    Score(Score),
    Report(bool),
}
#[derive(Clone)]
enum Action {
    Overview,
    Start(String, String),
    Question(i32, Option<String>),
    Answer(i32, i32, String),
    Complete(i32),
    Report(i32, String, String, String),
}
impl Action {
    fn perform(self, api: &PitCrewApiClient, cancel: &AtomicBool) -> Option<Reply> {
        let current = || !cancel.load(Ordering::Acquire) && api.is_logged_in();
        if !current() {
            return None;
        }
        match self {
            Self::Overview => {
                let country = api.get_quiz_countries()?;
                let rows = country
                    .as_array()
                    .map(Vec::as_slice)
                    .unwrap_or_else(|| list(&country, "countries"));
                let countries = rows
                    .iter()
                    .filter_map(|r| {
                        let code = text(r, "code");
                        (!code.is_empty()).then(|| (code, text(r, "name_en")))
                    })
                    .collect();
                if !current() {
                    return None;
                }
                let stats = api.get_quiz_stats();
                if !current() {
                    return None;
                }
                let board = api
                    .get_quiz_leaderboard()
                    .map(|b| list(&b, "leaderboard").iter().take(10).cloned().collect())
                    .unwrap_or_default();
                Some(Reply::Overview(Overview {
                    countries,
                    stats,
                    board,
                }))
            }
            Self::Start(country, lang) => {
                let mut candidates = vec![Some(lang.as_str())];
                if lang != "en" {
                    candidates.push(Some("en"));
                }
                candidates.push(None);
                for language in candidates {
                    if !current() {
                        return None;
                    }
                    if let Some(data) = api
                        .start_quiz(&country, None, language)
                        .filter(Value::is_object)
                    {
                        let mut session = number(&data, "session_id");
                        if session <= 0 {
                            session = number(&data, "quiz_id");
                        }
                        let ids: Vec<_> = list(&data, "question_ids")
                            .iter()
                            .filter_map(|v| {
                                v.as_i64()
                                    .and_then(|i| i32::try_from(i).ok())
                                    .filter(|id| *id > 0)
                            })
                            .collect();
                        if session <= 0 || ids.is_empty() {
                            return None;
                        }
                        let native = match country.to_ascii_uppercase().as_str() {
                            "NL" => "nl",
                            "DE" => "de",
                            "FR" => "fr",
                            "ES" => "es",
                            _ => "en",
                        };
                        return Some(Reply::Run(Run {
                            session,
                            ids,
                            index: 0,
                            language: language.map(str::to_owned),
                            report_language: language.unwrap_or(native).into(),
                        }));
                    }
                }
                None
            }
            Self::Question(id, lang) => {
                let row = api
                    .get_quiz_question(id, lang.as_deref())?
                    .as_object()?
                    .clone();
                let row = Value::Object(row);
                let mut options = list(&row, "options");
                if options.is_empty() {
                    options = list(&row, "answers");
                }
                let options: Vec<_> = options
                    .iter()
                    .filter_map(|opt| {
                        let mut key = text(opt, "key");
                        if key.is_empty() {
                            key = text(opt, "id");
                        }
                        (!key.is_empty()).then(|| (key, text(opt, "text")))
                    })
                    .collect();
                let mut image = text(&row, "image_full_url");
                if image.is_empty() {
                    image = text(&row, "image_url");
                }
                if options.is_empty() {
                    return None;
                }
                Some(Reply::Question(Question {
                    prompt: text(&row, "question"),
                    options,
                    image,
                }))
            }
            Self::Answer(session, id, key) => {
                let response = api.answer_quiz(session, id, &key)?.as_object()?.clone();
                let response = Value::Object(response);
                let correct = if response["correct"] == true {
                    key.clone()
                } else {
                    text(&response, "correct_answer")
                };
                Some(Reply::Answer(Answer {
                    chosen: key,
                    correct,
                    explanation: text(&response, "explanation"),
                }))
            }
            Self::Complete(id) => {
                let response = api.complete_quiz(id)?.as_object()?.clone();
                let row = Value::Object(response);
                let correct = number(&row, "correct_answers");
                let total = number(&row, "total_questions");
                let percentage = row["score_percentage"].as_f64().unwrap_or_else(|| {
                    if total > 0 {
                        100. * f64::from(correct) / f64::from(total)
                    } else {
                        0.
                    }
                });
                Some(Reply::Score(Score {
                    correct,
                    total,
                    percentage,
                    passed: row["passed"].as_bool().unwrap_or(percentage >= 70.),
                }))
            }
            Self::Report(id, kind, details, lang) => {
                let data = api.report_quiz_question(id, &kind, &details, Some(&lang))?;
                Some(Reply::Report(data["success"].as_bool().unwrap_or(false)))
            }
        }
    }
}

#[derive(Default)]
pub(super) struct Quiz {
    overview: Option<Overview>,
    country: String,
    run: Option<Run>,
    question: Option<Question>,
    answer: Option<Answer>,
    score: Option<Score>,
    request: Option<mpsc::Receiver<Option<Reply>>>,
    retry: Option<Action>,
    status: Option<String>,
    auto_advance: Option<Instant>,
    reporting: bool,
    /// The report of this question went out (QuizReportConfirmation).
    reported: bool,
    /// The answer picked, marked while the server checks it.
    picked: Option<String>,
    kind: usize,
    description: String,
    image_job: Option<mpsc::Receiver<Option<egui::ColorImage>>>,
    texture: Option<egui::TextureHandle>,
    image_failed: bool,
    cancel: Arc<AtomicBool>,
}
impl Drop for Quiz {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}
const REPORTS: [(&str, &str); 5] = [
    ("wrong_answer", "x.wrong_answer"),
    ("wrong_image", "x.wrong_picture"),
    ("bad_translation", "x.bad_translation"),
    ("unclear_question", "x.unclear_question"),
    ("other", "x.other"),
];
impl Quiz {
    fn fetch(&mut self, api: &Api, action: Action) {
        if self.request.is_some() {
            return;
        }
        self.status = None;
        self.retry = Some(action.clone());
        let (tx, rx) = mpsc::sync_channel(1);
        self.request = Some(rx);
        let api = api.clone();
        let cancel = self.cancel.clone();
        thread::spawn(move || {
            let _ = tx.send(action.perform(&api, &cancel));
        });
    }
    fn next(&mut self, api: &Api) {
        self.question = None;
        self.answer = None;
        self.auto_advance = None;
        self.reporting = false;
        self.reported = false;
        self.picked = None;
        self.description.clear();
        self.image_job = None;
        self.texture = None;
        self.image_failed = false;
        if let Some(run) = &self.run {
            let action = match run.ids.get(run.index) {
                Some(id) => Action::Question(*id, run.language.clone()),
                None => Action::Complete(run.session),
            };
            self.fetch(api, action);
        }
    }
    fn poll(&mut self, ui: &mut egui::Ui, api: &Api) {
        if let Some(image) = &self.image_job {
            match image.try_recv() {
                Ok(Some(color)) => {
                    self.texture = Some(ui.ctx().load_texture(
                        "quiz-sign",
                        color,
                        egui::TextureOptions::LINEAR,
                    ));
                    self.image_job = None;
                }
                Ok(None) | Err(mpsc::TryRecvError::Disconnected) => {
                    self.image_failed = true;
                    self.image_job = None;
                }
                Err(mpsc::TryRecvError::Empty) => {}
            }
        }
        let Some(rx) = &self.request else { return };
        let reply = match rx.try_recv() {
            Ok(reply) => reply,
            Err(mpsc::TryRecvError::Empty) => return,
            Err(mpsc::TryRecvError::Disconnected) => None,
        };
        self.request = None;
        let Some(reply) = reply else {
            // An unanswered report remains editable. A question or completion can be retried in place.
            self.status = Some(L::get_args(
                "ui.quiz.error",
                &[L::get("ui.error.unknown").into()],
            ));
            return;
        };
        self.retry = None;
        match reply {
            Reply::Overview(view) => {
                if !view.countries.iter().any(|(c, _)| c == &self.country) {
                    self.country = view
                        .countries
                        .first()
                        .map(|(c, _)| c.clone())
                        .unwrap_or_default();
                }
                self.overview = Some(view);
            }
            Reply::Run(run) => {
                self.run = Some(run);
                self.score = None;
                self.next(api);
            }
            Reply::Question(q) => {
                if !q.image.is_empty() {
                    let raw = q.image.clone();
                    let (tx, rx) = mpsc::sync_channel(1);
                    self.image_job = Some(rx);
                    thread::spawn(move || {
                        let _ = tx.send(picture::fetch(&raw));
                    });
                }
                self.question = Some(q);
            }
            Reply::Answer(a) => {
                self.answer = Some(a);
                self.auto_advance = Some(Instant::now() + Duration::from_secs(4));
            }
            Reply::Report(ok) => {
                self.status = (!ok).then(|| L::get("ui.quiz.report_failed"));
                self.reported = ok;
                self.reporting = !ok;
                if ok {
                    self.auto_advance = Some(Instant::now() + Duration::from_millis(1500));
                }
            }
            Reply::Score(score) => {
                self.score = Some(score);
                self.run = None;
            }
        }
    }
    pub fn ui(&mut self, ui: &mut egui::Ui, api: &Api) {
        egui::Frame::new().inner_margin(egui::Margin::same(15)).show(ui, |ui| {
            // Quiz Header
            style::bold(ui, L::get("x.pitcrew_quiz"), 16., TEAL);
            ui.add_space(4.);
            style::label(ui, L::get("x.test_your_knowledge_of_motorsport_circui"), 11., white(0x80));
            ui.add_space(10.);
            if !api.is_logged_in() {
                style::card(white(0x08), 8, 15, 15).show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.vertical_centered(|ui| style::bold(ui, L::get("ui.quiz.login_prompt"), 18., TEAL));
                });
                return;
            }
            self.poll(ui, api);
            let waiting = self.request.is_some();
            if waiting || self.image_job.is_some() {
                ui.ctx().request_repaint_after(Duration::from_millis(80));
            }
            if self.overview.is_none() && !waiting && self.retry.is_none() {
                self.fetch(api, Action::Overview);
            }
            let right = 250.;
            let left = (ui.available_width() - right - 16.).max(260.);
            ui.horizontal_top(|ui| {
                ui.spacing_mut().item_spacing.x = 16.;
                // LEFT: Quiz Area
                ui.allocate_ui(egui::vec2(left, 0.), |ui| {
                    style::card(white(0x08), 8, 15, 15).show(ui, |ui| {
                        ui.set_width(left - 30.);
                        self.quiz_area(ui, api, waiting);
                    });
                });
                // RIGHT: Stats + Leaderboard
                ui.allocate_ui(egui::vec2(right, 0.), |ui| {
                    style::card(white(0x08), 8, 12, 12).show(ui, |ui| {
                        ui.set_width(right - 24.);
                        stats(ui, self.overview.as_ref());
                    });
                });
            });
        });
    }

    fn quiz_area(&mut self, ui: &mut egui::Ui, api: &Api, waiting: bool) {
        if let Some(message) = &self.status {
            style::label(ui, message.clone(), 10., style::alpha(RED, 0xC0));
            ui.add_space(6.);
        }
        if let Some(action) = self.retry.as_ref().filter(|_| !waiting) {
            if style::button(ui, L::get("x.refresh"), 11., style::alpha(RED, 0x30), (14., 6.)).clicked() {
                self.fetch(api, action.clone());
            }
            ui.add_space(6.);
        }
        let mut again = false;
        if let Some(s) = &self.score {
            // QuizResultPanel
            ui.vertical_centered(|ui| {
                style::bold(ui, L::get_args("ui.quiz.score", &[s.correct.into(), s.total.into()]), 18., TEAL);
                ui.add_space(8.);
                style::label(
                    ui,
                    L::get_args(
                        if s.passed { "ui.quiz.result_passed" } else { "ui.quiz.result_failed" },
                        &[format!("{:.0}", s.percentage).into()],
                    ),
                    12.,
                    white(0x80),
                );
                ui.add_space(12.);
                again = style::button(ui, L::get("x.again"), 12., style::alpha(RED, 0x30), (20., 8.)).clicked();
            });
            if again {
                self.score = None;
                self.fetch(api, Action::Overview);
            }
        } else if let Some(run) = self.run.as_ref() {
            let index = run.index;
            let session = run.session;
            let Some(&qid) = run.ids.get(index) else {
                if waiting {
                    ui.spinner();
                }
                return;
            };
            let lang = run.report_language.clone();
            // QuizQuestionPanel
            style::label(ui, L::get_args("ui.quiz.question_number", &[(index + 1).into(), run.ids.len().into()]), 11., TEAL);
            if run.language.as_deref() != Some(L::lang().as_str()) {
                ui.add_space(4.);
                let key = if run.language.as_deref() == Some("en") { "ui.quiz.language_fallback_en" } else { "ui.quiz.language_fallback_native" };
                style::label(ui, L::get(key), 10., YELLOW);
            }
            let mut selected = None;
            if let Some(q) = &self.question {
                ui.add_space(8.);
                style::label(ui, q.prompt.clone(), 14., Color32::WHITE);
                ui.add_space(8.);
                // The sign, on white as on the website
                if let Some(pic) = &self.texture {
                    egui::Frame::new().fill(Color32::WHITE).corner_radius(8).inner_margin(egui::Margin::same(10)).show(ui, |ui| {
                        ui.add(egui::Image::new(pic).max_size(egui::vec2(260., 150.)));
                    });
                    ui.add_space(10.);
                }
                for (key, name) in &q.options {
                    let (fill, border) = match (&self.answer, &self.picked) {
                        (Some(a), _) if *key == a.correct => (Color32::from_rgb(0x1A, 0x3A, 0x3A), TEAL),
                        (Some(a), _) if *key == a.chosen => (Color32::from_rgb(0x3A, 0x1A, 0x1A), RED),
                        (None, Some(p)) if p == key => (Color32::from_rgb(0x2A, 0x2A, 0x4A), Color32::from_rgb(0x6C, 0x5C, 0xE7)),
                        _ => (white(0x15), white(0x30)),
                    };
                    let open = self.answer.is_none() && self.picked.is_none() && !waiting;
                    if answer_button(ui, &format!("{key}. {name}"), fill, border, open) {
                        selected = Some(key.clone());
                    }
                    ui.add_space(6.);
                }
            } else if waiting {
                ui.add_space(8.);
                ui.spinner();
            }
            if let Some(key) = selected {
                self.picked = Some(key.clone());
                self.fetch(api, Action::Answer(session, qid, key));
            }
            if let Some(a) = &self.answer {
                if !a.explanation.is_empty() {
                    style::label(ui, format!("💡 {}", a.explanation), 11., white(0xC0));
                    ui.add_space(6.);
                }
                // QuizReportSection
                ui.add_space(4.);
                if !self.reporting && !self.reported {
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Min), |ui| {
                        if style::button_colored(ui, L::get("x.report_a_problem"), 10., Color32::TRANSPARENT, white(0x80), (8., 4.), true).clicked() {
                            self.reporting = true;
                            self.description.clear();
                            self.kind = 0;
                        }
                    });
                }
                if self.reporting {
                    self.report_ui(ui, api, qid, lang, waiting);
                }
                if self.reported {
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Min), |ui| {
                        style::label(ui, L::get("x.thanks_for_your_report"), 11., TEAL);
                    });
                }
                if !self.reporting && !waiting {
                    if self.auto_advance.is_some_and(|t| Instant::now() >= t) {
                        self.run.as_mut().unwrap().index += 1;
                        self.next(api);
                    } else {
                        ui.ctx().request_repaint_after(Duration::from_millis(200));
                    }
                }
            }
        } else if let Some(view) = &self.overview {
            // QuizStartPanel
            style::label(ui, L::get("x.choose_a_country"), 12., white(0xC0));
            ui.add_space(6.);
            let current = view
                .countries
                .iter()
                .find(|(code, _)| code == &self.country)
                .map(|(c, n)| label(c, n))
                .unwrap_or_else(|| "—".into());
            egui::ComboBox::from_id_salt("quiz-country")
                .width(300.)
                .selected_text(style::text(current, 11., Color32::WHITE))
                .show_ui(ui, |ui| {
                    for (code, fallback) in &view.countries {
                        ui.selectable_value(&mut self.country, code.clone(), label(code, fallback));
                    }
                });
            ui.add_space(6.);
            ui.scope(|ui| {
                ui.set_max_width(420.);
                style::label(ui, L::get("ui.quiz.rules_hint"), 10., white(0x80));
            });
            ui.add_space(15.);
            let start = style::button_colored(
                ui,
                L::get("x.start_quiz"),
                12.,
                style::alpha(RED, 0x30),
                Color32::WHITE,
                (20., 8.),
                !waiting && !self.country.is_empty(),
            );
            if start.clicked() {
                self.fetch(api, Action::Start(self.country.clone(), L::lang()));
            }
        } else if waiting {
            ui.spinner();
        }
    }

    fn report_ui(&mut self, ui: &mut egui::Ui, api: &Api, id: i32, lang: String, waiting: bool) {
        ui.add_space(6.);
        style::card(style::alpha(RED, 0x10), 6, 10, 10).show(ui, |ui| {
            ui.set_width(ui.available_width());
            style::label(ui, L::get("x.what_is_wrong"), 11., white(0xC0));
            ui.add_space(4.);
            egui::ComboBox::from_id_salt("quiz-report-type")
                .width(250.)
                .selected_text(style::text(L::get(REPORTS[self.kind].1), 11., Color32::WHITE))
                .show_ui(ui, |ui| {
                    for (i, (_, key)) in REPORTS.iter().enumerate() {
                        ui.selectable_value(&mut self.kind, i, L::get(key));
                    }
                });
            ui.add_space(8.);
            style::label(ui, L::get("x.explanation_optional"), 10., white(0x80));
            ui.add_space(4.);
            egui::Frame::new()
                .fill(white(0x15))
                .stroke(egui::Stroke::new(1.0_f32, white(0x30)))
                .inner_margin(egui::Margin::symmetric(6, 4))
                .show(ui, |ui| {
                    ui.add(
                        egui::TextEdit::multiline(&mut self.description)
                            .frame(false)
                            .text_color(Color32::WHITE)
                            .font(egui::FontId::proportional(11.))
                            .desired_rows(2)
                            .desired_width(f32::INFINITY),
                    );
                });
            ui.add_space(8.);
            ui.horizontal(|ui| {
                if style::button_colored(ui, L::get("x.send"), 11., style::alpha(RED, 0x30), Color32::WHITE, (14., 6.), !waiting).clicked() {
                    self.fetch(
                        api,
                        Action::Report(id, REPORTS[self.kind].0.into(), self.description.trim().into(), lang),
                    );
                }
                ui.add_space(8.);
                if style::button_colored(ui, L::get("x.cancel"), 11., white(0x10), white(0x80), (14., 6.), !waiting).clicked() {
                    self.reporting = false;
                    self.retry = None;
                    self.auto_advance = Some(Instant::now() + Duration::from_secs(1));
                }
            });
        });
    }
}

/// An answer as the QuizAnswerButton style draws it: 12 on #15FFFFFF with a 2 px #30FFFFFF rim, corner 6, the whole width;
/// under the mouse #1A1A2A with a #6C5CE7 rim.
fn answer_button(ui: &mut egui::Ui, caption: &str, fill: Color32, border: Color32, enabled: bool) -> bool {
    let id = ui.id().with(("quiz-answer", caption));
    let hovered = enabled && ui.ctx().read_response(id).is_some_and(|r| r.hovered());
    let (fill, border) = if hovered { (Color32::from_rgb(0x1A, 0x1A, 0x2A), Color32::from_rgb(0x6C, 0x5C, 0xE7)) } else { (fill, border) };
    let inner = egui::Frame::new()
        .fill(fill)
        .stroke(egui::Stroke::new(2.0_f32, border))
        .corner_radius(6)
        .inner_margin(egui::Margin::symmetric(12, 8))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            style::label(ui, caption, 12., Color32::WHITE);
        });
    let sense = if enabled { egui::Sense::click() } else { egui::Sense::hover() };
    let response = ui.interact(inner.response.rect, id, sense);
    let response = if enabled { response.on_hover_cursor(egui::CursorIcon::PointingHand) } else { response };
    enabled && response.clicked()
}

/// The right column: your stats, then the top ten.
fn stats(ui: &mut egui::Ui, overview: Option<&Overview>) {
    let line = |ui: &mut egui::Ui, text: String| {
        ui.add_space(2.);
        style::label(ui, text, 11., white(0xC0));
        ui.add_space(2.);
    };
    style::bold(ui, L::get("x.your_stats"), 12., TEAL);
    ui.add_space(8.);
    match overview.map(|o| &o.stats) {
        None => {
            style::label(ui, L::get("x.loading"), 11., white(0x60));
        }
        Some(None) => {}
        Some(Some(s)) => {
            {
                let countries = list(s, "country_stats");
                let sum = |k| countries.iter().map(|c| i64::from(number(c, k))).sum::<i64>();
                let (total, correct) = if countries.is_empty() {
                    (i64::from(number(s, "total_quizzes")), i64::from(number(s, "total_correct")))
                } else {
                    (sum("total_sessions"), sum("total_correct"))
                };
                let count = sum("total_questions_answered");
                let avg = if count > 0 { 100. * correct as f64 / count as f64 } else { 0. };
                line(ui, L::get_args("ui.quiz.stats_quizzes", &[total.to_string().into()]));
                line(ui, L::get_args("ui.quiz.stats_correct", &[correct.to_string().into()]));
                line(ui, L::get_args("ui.quiz.stats_avg", &[format!("{avg:.1}").into()]));
            }
        }
    }
    ui.add_space(15.);
    style::bold(ui, L::get("x.top_players"), 12., RED);
    ui.add_space(8.);
    match overview {
        None => {
            style::label(ui, L::get("x.loading"), 11., white(0x60));
        }
        Some(o) => {
            for (i, row) in o.board.iter().enumerate() {
                let score = if row.get("best_score").is_some() { number(row, "best_score") } else { number(row, "total_score") };
                let name = match text(row, "username") {
                    n if n.is_empty() => "?".to_owned(),
                    n => n,
                };
                line(ui, L::get_args("ui.leaderboard.points_line", &[(i + 1).into(), name.into(), style::n0(i64::from(score)).into()]));
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;
    fn api(s: &TestServer) -> Api {
        let api = Arc::new(PitCrewApiClient::new());
        api.set_base_url(&s.url());
        s.push(
            200,
            r#"{"user_id":42,"username":"driver","token":"fixture-session"}"#,
        );
        assert!(api.login("driver", "fixture", None).success);
        s.take();
        api
    }
    fn wait(q: &mut Quiz, api: &Api) {
        let ctx = egui::Context::default();
        let limit = Instant::now() + Duration::from_secs(3);
        while q.request.is_some() && Instant::now() < limit {
            let _ = ctx.run(Default::default(), |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| q.ui(ui, api));
            });
            thread::sleep(Duration::from_millis(5));
        }
        assert!(q.request.is_none());
    }
    #[test]
    fn native_language_fallback_answer_report_and_completion_keep_the_same_session_and_question() {
        let server = TestServer::start();
        let api = api(&server);
        let mut quiz = Quiz::default();
        server.push(
            200,
            r#"{"countries":[{"code":"NL","name_en":"Netherlands"}]}"#,
        );
        server.push(200,r#"{"country_stats":[{"total_sessions":2,"total_correct":3,"total_questions_answered":4}]}"#);
        server.push(
            200,
            r#"{"leaderboard":[{"username":"fixture","best_score":4}]}"#,
        );
        quiz.fetch(&api, Action::Overview);
        wait(&mut quiz, &api);
        assert_eq!(quiz.country, "NL");
        assert_eq!(quiz.overview.as_ref().unwrap().board.len(), 1);
        server.take();
        server.push(404, "{}");
        server.push(404, "{}");
        server.push(200, r#"{"quiz_id":"37","question_ids":[172]}"#);
        server.push(200,r#"{"question":"Which option?","answers":[{"id":"A","text":"First"},{"key":"B","text":"Second"}]}"#);
        quiz.fetch(&api, Action::Start("NL".into(), "pl".into()));
        wait(&mut quiz, &api);
        let calls = server.take();
        assert_eq!(calls.len(), 4);
        assert_eq!(calls[3].target, "/api/quiz/question/172");
        let bodies: Vec<Value> = calls[..3]
            .iter()
            .map(|r| serde_json::from_slice(&r.body).unwrap())
            .collect();
        assert_eq!(bodies[0]["language"], "pl");
        assert_eq!(bodies[1]["language"], "en");
        assert!(bodies[2].get("language").is_none());
        let run = quiz.run.as_ref().unwrap();
        assert_eq!((run.session, run.report_language.as_str()), (37, "nl"));
        assert_eq!(quiz.question.as_ref().unwrap().options.len(), 2);
        server.push(
            200,
            r#"{"correct":false,"correct_answer":"B","explanation":"Fixture explanation"}"#,
        );
        quiz.fetch(&api, Action::Answer(37, 172, "A".into()));
        wait(&mut quiz, &api);
        assert_eq!(quiz.answer.as_ref().unwrap().correct, "B");
        quiz.reporting = true;
        quiz.auto_advance = Some(Instant::now());
        server.push(200, r#"{"success":true}"#);
        quiz.fetch(
            &api,
            Action::Report(172, "wrong_image".into(), "Fixture".into(), "nl".into()),
        );
        wait(&mut quiz, &api);
        assert!(!quiz.reporting);
        assert_eq!(quiz.run.as_ref().unwrap().index, 0);
        let calls = server.take();
        assert_eq!(calls[0].target, "/api/quiz/answer");
        assert_eq!(calls[1].target, "/api/quiz/report");
        assert_eq!(
            serde_json::from_slice::<Value>(&calls[1].body).unwrap()["language"],
            "nl"
        );
        server.push(503, "{}");
        quiz.run.as_mut().unwrap().index = 1;
        quiz.next(&api);
        wait(&mut quiz, &api);
        assert!(matches!(quiz.retry, Some(Action::Complete(37))));
        server.push(
            200,
            r#"{"total_questions":1,"correct_answers":0,"score_percentage":0,"passed":false}"#,
        );
        quiz.fetch(&api, quiz.retry.clone().unwrap());
        wait(&mut quiz, &api);
        assert!(quiz.run.is_none());
        assert!(!quiz.score.as_ref().unwrap().passed);
        let calls = server.take();
        assert_eq!(calls.len(), 2);
        assert!(calls.iter().all(|r| r.target == "/api/quiz/complete"
            && serde_json::from_slice::<Value>(&r.body).unwrap()["session_id"] == 37));
    }
}
