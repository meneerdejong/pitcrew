//! Community > Forum, laid out as MainWindow.Forum.cs: the topic cards, a topic with its replies and a reply box, a new
//! topic.
use super::style::{self, white, RED, TEAL};
use eframe::egui::{self, Color32};
use pitcrew_services::{api::PitCrewApiClient, phrases::L};
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::sync::{mpsc, Arc};

#[derive(Default, Clone, Copy)]
enum View {
    #[default]
    Topics,
    New,
    Topic(i32),
}
enum Job {
    List,
    Read(i32),
    Create { title: String, body: String },
    Reply(i32, String),
}
enum Answer {
    List(Vec<Value>),
    Topic(i32, Value),
    Posted { created: bool, id: i32 },
    Error(&'static str),
}
impl Job {
    fn run(self, api: &PitCrewApiClient) -> Answer {
        let failed = Answer::Error("ui.forum.load_failed");
        if !api.is_logged_in() {
            return Answer::Error("ui.forum.login");
        }
        match self {
            Self::List => api
                .get_json("/api/forum/topics?page=1&limit=50")
                .and_then(|v| v.get("topics")?.as_array().cloned())
                .map(Answer::List)
                .unwrap_or(failed),
            Self::Read(id) => api
                .get_json(&format!("/api/forum/topics/{id}"))
                .filter(|v| v["topic"].is_object())
                .map(|v| Answer::Topic(id, v))
                .unwrap_or(failed),
            Self::Create { title, body } => {
                let (ok, value) =
                    api.post_json_payload("/api/forum/topics", &json!({"title":title,"body":body}));
                if ok {
                    Answer::Posted {
                        created: true,
                        id: value
                            .as_ref()
                            .and_then(|v| number(&v["topic"], "id"))
                            .unwrap_or(0),
                    }
                } else {
                    Answer::Error("ui.forum.post_failed")
                }
            }
            Self::Reply(id, body) => {
                if api
                    .post_json_payload(
                        &format!("/api/forum/topics/{id}/replies"),
                        &json!({"body":body}),
                    )
                    .0
                {
                    Answer::Posted { created: false, id }
                } else {
                    Answer::Error("ui.forum.post_failed")
                }
            }
        }
    }
}

fn number(v: &Value, key: &str) -> Option<i32> {
    i32::try_from(v[key].as_i64()?).ok()
}
fn flag(v: &Value, key: &str) -> bool {
    v[key].as_bool() == Some(true) || v[key].as_i64().is_some_and(|n| n != 0)
}
fn text<'a>(v: &'a Value, key: &str) -> &'a str {
    v[key].as_str().unwrap_or_default()
}
/// ForumPost: #12FFFFFF, the opening post with a teal edge, a reply indented 16; "author · when" in teal over the text.
fn post_card(ui: &mut egui::Ui, row: &Value, accent: bool) {
    egui::Frame::new().inner_margin(egui::Margin { left: if accent { 0 } else { 16 }, ..Default::default() }).show(ui, |ui| {
        let card = style::card(white(0x12), 6, 10, 8)
            .inner_margin(egui::Margin { left: if accent { 12 } else { 10 }, right: 10, top: 8, bottom: 8 })
            .show(ui, |ui| {
                ui.set_width(ui.available_width());
                style::label(ui, format!("{} · {}", text(row, "author_name"), style::date_time(text(row, "created_at"))), 10., TEAL);
                ui.add_space(3.);
                style::label(ui, text(row, "body"), 12., Color32::from_rgb(0xDD, 0xDD, 0xDD));
            });
        if accent {
            let r = card.response.rect;
            ui.painter().rect_filled(egui::Rect::from_min_max(r.min, egui::pos2(r.left() + 2., r.bottom())), 0, TEAL);
        }
    });
    ui.add_space(6.);
}
/// ForumTextBox: #20FFFFFF, no border, 12.
fn text_box(ui: &mut egui::Ui, value: &mut String, hint: String, rows: usize, limit: usize) {
    egui::Frame::new().fill(white(0x20)).inner_margin(egui::Margin::symmetric(8, 6)).show(ui, |ui| {
        let edit = if rows > 1 { egui::TextEdit::multiline(value).desired_rows(rows) } else { egui::TextEdit::singleline(value) };
        ui.add(
            edit.frame(false)
                .char_limit(limit)
                .text_color(Color32::WHITE)
                .font(egui::FontId::proportional(12.))
                .hint_text(style::text(hint, 12., white(0x80)))
                .desired_width(f32::INFINITY),
        );
    });
    ui.add_space(6.);
}
/// ForumButton: red when it is the main one, else #30FFFFFF.
fn forum_button(ui: &mut egui::Ui, caption: String, primary: bool) -> bool {
    style::button(ui, caption, 11., if primary { RED } else { white(0x30) }, (12., 5.)).clicked()
}
/// ForumNote: 11, #80FFFFFF, Margin 4,12,4,0.
fn forum_note(ui: &mut egui::Ui, text: String) {
    ui.add_space(12.);
    egui::Frame::new().inner_margin(egui::Margin::symmetric(4, 0)).show(ui, |ui| style::label(ui, text, 11., white(0x80)));
}

#[derive(Default)]
pub(super) struct Forum {
    view: View,
    list: Vec<Value>,
    detail: Option<Value>,
    request: Option<mpsc::Receiver<Answer>>,
    requested: bool,
    title: String,
    body: String,
    replies: BTreeMap<i32, String>,
    error: Option<&'static str>,
}

impl Forum {
    fn start(&mut self, api: &Arc<PitCrewApiClient>, job: Job) {
        self.error = None;
        let api = api.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        self.request = Some(rx);
        std::thread::spawn(move || {
            let _ = tx.send(job.run(&api));
        });
    }
    fn apply(&mut self, answer: Answer) -> Option<Job> {
        match answer {
            Answer::Error(e) => self.error = Some(e),
            Answer::List(list) => {
                self.view = View::Topics;
                self.list = list;
            }
            Answer::Topic(id, data) => {
                self.view = View::Topic(id);
                self.detail = Some(data);
            }
            Answer::Posted { created, id } => {
                if created {
                    self.title.clear();
                    self.body.clear();
                } else {
                    self.replies.remove(&id);
                }
                self.detail = None;
                self.view = if id > 0 {
                    View::Topic(id)
                } else {
                    View::Topics
                };
                return Some(if id > 0 { Job::Read(id) } else { Job::List });
            }
        }
        None
    }
    /// Re-read the visible topic, including after a failed reply refresh. Keep drafts intact.
    pub(super) fn reload(&mut self) {
        if self.request.is_none() {
            self.requested = false;
        }
    }

    fn refresh_job(&self) -> Option<Job> {
        match self.view {
            View::Topics => Some(Job::List),
            View::Topic(id) => Some(Job::Read(id)),
            View::New => None,
        }
    }

    pub(super) fn ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>) {
        if let Some(rx) = &self.request {
            let answer = match rx.try_recv() {
                Ok(value) => Some(value),
                Err(mpsc::TryRecvError::Disconnected) => {
                    Some(Answer::Error("ui.forum.load_failed"))
                }
                Err(mpsc::TryRecvError::Empty) => None,
            };
            if let Some(value) = answer {
                self.request = None;
                if let Some(job) = self.apply(value) {
                    self.start(api, job);
                }
            }
        }
        if !api.is_logged_in() {
            forum_note(ui, L::get("ui.forum.login"));
            return;
        }
        if !self.requested && self.request.is_none() {
            self.requested = true;
            if let Some(job) = self.refresh_job() {
                self.start(api, job);
            }
        }
        let busy = self.request.is_some();
        if busy {
            ui.ctx().request_repaint_after(std::time::Duration::from_millis(100));
        }
        let error = self.error.map(|error| {
            if error == "ui.forum.post_failed" {
                L::get_args(error, &[L::get("ui.chat.not_sent").into()])
            } else {
                L::get(error)
            }
        });
        let mut job = None;
        // Keep the submitted draft stable until the server accepts or rejects it.
        ui.add_enabled_ui(!busy, |ui| match self.view {
            View::Topics => {
                ui.horizontal(|ui| {
                    style::bold(ui, format!("📋 {}", L::get("ui.forum.topics")), 13., Color32::WHITE);
                    if busy {
                        ui.spinner();
                    }
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if forum_button(ui, L::get("ui.forum.new_topic"), true) {
                            self.view = View::New;
                            self.error = None;
                        }
                    });
                });
                ui.add_space(8.);
                if let Some(error) = error {
                    forum_note(ui, error);
                } else if !busy && self.list.is_empty() {
                    forum_note(ui, L::get("ui.forum.empty"));
                }
                for topic in &self.list {
                    let Some(id) = number(topic, "id").filter(|id| *id > 0) else {
                        continue;
                    };
                    let pin = if flag(topic, "is_pinned") { "📌 " } else { "" };
                    let lock = if flag(topic, "is_locked") { "🔒 " } else { "" };
                    let last = topic["last_reply_at"]
                        .as_str()
                        .filter(|s| !s.is_empty())
                        .unwrap_or_else(|| text(topic, "created_at"));
                    let card = style::card(white(0x12), 6, 10, 8).show(ui, |ui| {
                        ui.set_width(ui.available_width());
                        style::bold(ui, format!("{pin}{lock}{}", text(topic, "title")), 12., Color32::WHITE);
                        ui.add_space(2.);
                        style::label(
                            ui,
                            L::get_args(
                                "ui.forum.meta",
                                &[
                                    text(topic, "author_name").into(),
                                    number(topic, "reply_count").unwrap_or(0).into(),
                                    style::date_time(last).into(),
                                ],
                            ),
                            10.,
                            white(0x80),
                        );
                    });
                    let click = ui.interact(card.response.rect, ui.id().with(("forum-topic", id)), egui::Sense::click());
                    if click.on_hover_cursor(egui::CursorIcon::PointingHand).clicked() && !busy {
                        self.view = View::Topic(id);
                        self.detail = None;
                        job = Some(Job::Read(id));
                    }
                    ui.add_space(6.);
                }
            }
            View::New => {
                style::bold(ui, format!("✏️ {}", L::get("ui.forum.new_topic")), 14., Color32::WHITE);
                ui.add_space(8.);
                text_box(ui, &mut self.title, L::get("ui.forum.title_placeholder"), 1, 200);
                text_box(ui, &mut self.body, L::get("ui.forum.body_placeholder"), 7, 5000);
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if forum_button(ui, L::get("ui.forum.post"), true) && !busy {
                        if self.title.trim().is_empty() || self.body.trim().is_empty() {
                            self.error = Some("ui.forum.need_both");
                        } else {
                            job = Some(Job::Create {
                                title: self.title.trim().into(),
                                body: self.body.trim().into(),
                            });
                        }
                    }
                    if forum_button(ui, L::get("ui.forum.cancel"), false) {
                        self.view = View::Topics;
                        self.error = None;
                        job = Some(Job::List);
                    }
                });
                if let Some(error) = error {
                    forum_note(ui, error);
                }
            }
            View::Topic(id) => {
                if forum_button(ui, format!("← {}", L::get("ui.forum.back")), false) {
                    self.view = View::Topics;
                    self.error = None;
                    job = Some(Job::List);
                }
                if busy {
                    ui.spinner();
                }
                if let Some(error) = &error {
                    forum_note(ui, error.clone());
                }
                if let Some(data) = &self.detail {
                    let topic = &data["topic"];
                    ui.add_space(8.);
                    style::bold(ui, text(topic, "title"), 15., Color32::WHITE);
                    ui.add_space(6.);
                    post_card(ui, topic, true);
                    if let Some(replies) = data["replies"].as_array() {
                        for reply in replies {
                            post_card(ui, reply, false);
                        }
                    }
                    if flag(topic, "is_locked") {
                        forum_note(ui, format!("🔒 {}", L::get("ui.forum.locked")));
                    } else {
                        let draft = self.replies.entry(id).or_default();
                        ui.push_id(("topic-reply", id), |ui| {
                            text_box(ui, draft, L::get("ui.forum.reply_placeholder"), 3, 5000);
                        });
                        let empty = draft.trim().is_empty();
                        let body = draft.trim().to_owned();
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            if forum_button(ui, L::get("ui.forum.reply"), true) && !empty && !busy {
                                job = Some(Job::Reply(id, body));
                            }
                        });
                    }
                }
            }
        });
        if let Some(job) = job {
            if self.request.is_none() {
                self.start(api, job);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn refresh_follows_the_open_topic_without_discarding_an_unsubmitted_draft() {
        let mut forum = Forum { view: View::Topic(9), requested: true, ..Default::default() };
        forum.replies.insert(9, "draft".into());
        forum.reload();
        assert!(!forum.requested);
        assert!(matches!(forum.refresh_job(), Some(Job::Read(9))));
        forum.apply(Answer::Topic(9, json!({"topic":{"id":9}})));
        assert_eq!(forum.replies[&9], "draft");
        forum.view = View::New;
        assert!(forum.refresh_job().is_none());
    }

    #[test]
    fn failed_posts_keep_drafts_and_acknowledgements_clear_only_their_own_draft() {
        let mut forum = Forum {
            title: "setup help".into(),
            body: "which tyres?".into(),
            ..Default::default()
        };
        forum.replies.extend([(3, "one".into()), (4, "two".into())]);
        assert!(forum.apply(Answer::Error("ui.forum.post_failed")).is_none());
        assert_eq!(forum.body, "which tyres?");
        assert!(matches!(
            forum.apply(Answer::Posted {
                created: false,
                id: 3
            }),
            Some(Job::Read(3))
        ));
        assert!(!forum.replies.contains_key(&3));
        assert_eq!(forum.replies[&4], "two");
        assert!(matches!(
            forum.apply(Answer::Posted {
                created: true,
                id: 8
            }),
            Some(Job::Read(8))
        ));
        assert!(forum.body.is_empty());
        assert!(forum.title.is_empty());
    }
}

#[cfg(test)]
mod wire_tests {
    use super::*;
    use crate::profile_sync::test_server::TestServer;

    #[test]
    fn guest_makes_no_request_and_signed_in_topics_use_the_existing_forum_protocol() {
        let server=TestServer::start();
        let api=PitCrewApiClient::new();
        api.set_base_url(&server.url());
        assert!(matches!(Job::List.run(&api), Answer::Error("ui.forum.login")));
        assert!(server.take().is_empty());
        server.push(200,r#"{"user_id":42,"username":"driver","token":"test-only"}"#);
        assert!(api.login("driver","test",None).success);
        server.take();
        server.push(201,r#"{"topic":{"id":7}}"#);
        assert!(matches!(Job::Create{title:"Setup".into(),body:"Tyres?".into()}.run(&api),Answer::Posted{created:true,id:7}));
        let sent=server.take();
        assert_eq!(sent[0].method,"POST");assert_eq!(sent[0].target,"/api/forum/topics");
        assert_eq!(serde_json::from_str::<Value>(&sent[0].text()).unwrap(),json!({"title":"Setup","body":"Tyres?"}));
        server.push(200,r#"{"topic":{"id":7,"is_locked":1},"replies":[]}"#);
        match Job::Read(7).run(&api){Answer::Topic(7,v)=>assert!(flag(&v["topic"],"is_locked")),_=>panic!("topic expected")}
    }
}
