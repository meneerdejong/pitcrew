//! Racing feed. A failed toggle is resolved by reading the server's view again.
//!
//! Laid out as the C# Paddock (MainWindow.xaml "SUB-TAB: PADDOCK", MainWindow.Paddock.cs): the heading with the
//! All / Following chips, the search box, then a card per post with the writer's colour along its left edge, a round
//! avatar, the text, ♥ and 💬 counts, Like and Comments, and the replies straight under their post.
use super::style::{self, white, GOLD, RED, TEAL, YELLOW};
use eframe::egui::{self, Color32};
use pitcrew_services::{api::PitCrewApiClient, phrases::L, storage::LocalTelemetryStore};
use serde_json::{json, Value};
use std::collections::BTreeMap;
use std::sync::{mpsc, Arc};

fn text<'a>(row: &'a Value, key: &str) -> &'a str {
    row[key].as_str().unwrap_or_default()
}
fn id(row: &Value, key: &str) -> i32 {
    row[key]
        .as_i64()
        .and_then(|n| i32::try_from(n).ok())
        .unwrap_or_default()
}
/// The writer's colour along the card's edge (CoachKleur, RijderKleur #457B9D).
const DRIVER: Color32 = Color32::from_rgb(69, 123, 157);
fn coach(name: &str) -> (&'static str, &'static str, Color32) {
    let (name, key, rgb) = match name.to_lowercase().as_str() {
        "jack" => ("Jack", "ui.paddock.role_jack", [78, 205, 196]),
        "carlo" => ("Carlo", "ui.paddock.role_carlo", [230, 57, 70]),
        "fred" => ("Fred & Ed", "ui.paddock.role_fred", [255, 217, 61]),
        "max" => ("Max", "ui.paddock.role_max", [108, 92, 231]),
        _ => ("PitCrew", "", [69, 123, 157]),
    };
    (name, key, Color32::from_rgb(rgb[0], rgb[1], rgb[2]))
}
type Relations = BTreeMap<i32, String>;
type Comments = BTreeMap<i32, Option<Vec<Value>>>;
enum Action {
    Load(bool),
    Comments(i32),
    Like(i32),
    Reply(i32, String),
    Follow(i32, bool),
}
enum Answer {
    Feed(Vec<Value>, Option<Relations>, Comments),
    Comments(i32, Option<Vec<Value>>),
    Liked(i32, bool, i32),
    Posted(i32, String),
    ReplyFailed(i32),
    Followed,
    Uncertain,
    Error(&'static str),
}
fn read_comments(api: &PitCrewApiClient, post: i32) -> Option<Vec<Value>> {
    api.get_json(&format!("/api/feed/{post}/comments"))
        .and_then(|v| v.get("comments")?.as_array().cloned())
}
impl Action {
    fn fetch(self, api: &PitCrewApiClient) -> Answer {
        if !api.is_logged_in() {
            return Answer::Error("ui.paddock.login_first");
        }
        match self {
            Self::Load(followed) => {
                let route = if followed {
                    "/api/feed?limit=30&following=1"
                } else {
                    "/api/feed?limit=30"
                };
                let Some(posts) = api
                    .get_json(route)
                    .and_then(|v| v.get("posts")?.as_array().cloned())
                else {
                    return Answer::Error("ui.paddock.load_failed");
                };
                let relations = api.get_json("/api/users/relationships").and_then(|data| {
                    Some(
                        data.get("relationships")?
                            .as_array()?
                            .iter()
                            .map(|v| (id(v, "target_user_id"), text(v, "type").to_owned()))
                            .collect(),
                    )
                });
                let posts: Vec<Value> = posts.into_iter().filter(|v| id(v, "id") > 0).collect();
                // The replies under every post that has some, as the C# card loads them
                let comments = posts
                    .iter()
                    .filter(|p| id(p, "comment_count") > 0)
                    .map(|p| (id(p, "id"), read_comments(api, id(p, "id"))))
                    .collect();
                Answer::Feed(posts, relations, comments)
            }
            Self::Comments(post) => Answer::Comments(post, read_comments(api, post)),
            Self::Like(post) => {
                let (ok, data) =
                    api.post_json_payload(&format!("/api/feed/{post}/like"), &json!({}));
                if ok {
                    if let Some((liked, count)) = data.and_then(|v| {
                        Some((
                            v["liked"].as_bool()?,
                            i32::try_from(v["like_count"].as_i64()?).ok()?,
                        ))
                    }) {
                        return Answer::Liked(post, liked, count);
                    }
                }
                Answer::Uncertain
            }
            Self::Reply(post, body) => {
                if api
                    .post_json_payload(&format!("/api/feed/{post}/comments"), &json!({"body":body}))
                    .0
                {
                    Answer::Posted(post, body)
                } else {
                    Answer::ReplyFailed(post)
                }
            }
            Self::Follow(user, remove) => {
                let ok = if remove {
                    api.remove_relationship(user)
                } else {
                    api.add_relationship(user, "following")
                };
                if ok {
                    Answer::Followed
                } else {
                    Answer::Uncertain
                }
            }
        }
    }
}

#[derive(Default)]
pub(super) struct Paddock {
    requested: bool,
    filter_loaded: bool,
    following: bool,
    search: String,
    posts: Vec<Value>,
    relations: Option<Relations>,
    /// The post clicked: its Follow button shows.
    opened: Option<i32>,
    /// The post whose reply box is open.
    replying: Option<i32>,
    comments: Comments,
    drafts: BTreeMap<i32, String>,
    failed_reply: Option<i32>,
    request: Option<mpsc::Receiver<Answer>>,
    status: Option<&'static str>,
}

impl Paddock {
    pub(super) fn search(&self) -> &str {
        self.search.trim()
    }

    fn restore_filter(&mut self, store: &LocalTelemetryStore) {
        if !self.filter_loaded {
            self.following = store.get_coach_setting("ui_paddock_following").ok().flatten()
                .is_some_and(|value| value.eq_ignore_ascii_case("true"));
            self.filter_loaded = true;
        }
    }

    fn select_filter(&mut self, store: &LocalTelemetryStore, following: bool) -> Option<Action> {
        if self.following == following || self.request.is_some() {
            return None;
        }
        let value = if following { "True" } else { "False" };
        if store.save_coach_setting("ui_paddock_following", value).is_err() {
            self.status = Some("ui.paddock.load_failed");
            return None;
        }
        self.following = following;
        self.posts.clear();
        self.opened = None;
        self.replying = None;
        Some(Action::Load(following))
    }

    /// Read the timeline again the next time the page is drawn.
    pub(super) fn reload(&mut self) {
        self.requested = false;
    }
    fn start(&mut self, api: &Arc<PitCrewApiClient>, action: Action) {
        let api = api.clone();
        let (tx, rx) = mpsc::sync_channel(1);
        self.request = Some(rx);
        std::thread::spawn(move || {
            let _ = tx.send(action.fetch(&api));
        });
    }
    fn apply(&mut self, result: Answer) -> Option<Action> {
        match result {
            Answer::Feed(mut posts, relations, comments) => {
                for post in &mut posts {
                    if let Some(Some(rows)) = comments.get(&id(post, "id")) {
                        post["comment_count"] = rows.len().into();
                    }
                }
                self.posts = posts;
                self.relations = relations;
                self.comments = comments;
            }
            Answer::Comments(post, rows) => {
                if let (Some(rows), Some(row)) = (&rows, self.posts.iter_mut().find(|row| id(row, "id") == post)) {
                    row["comment_count"] = rows.len().into();
                }
                self.comments.insert(post, rows);
            }
            Answer::Liked(post, liked, count) => {
                if let Some(row) = self.posts.iter_mut().find(|row| id(row, "id") == post) {
                    row["like_count"] = count.into();
                    row["user_liked"] = liked.into();
                }
            }
            Answer::Followed => return Some(Action::Load(self.following)),
            Answer::Posted(post, body) => {
                if self.drafts.get(&post).is_some_and(|s| s.trim() == body) {
                    self.drafts.remove(&post);
                }
                self.failed_reply = None;
                return Some(Action::Comments(post));
            }
            Answer::ReplyFailed(post) => self.failed_reply = Some(post),
            Answer::Uncertain => {
                self.status = Some("ui.paddock.load_failed");
                return Some(Action::Load(self.following));
            }
            Answer::Error(key) => self.status = Some(key),
        }
        None
    }
    pub(super) fn ui(&mut self, ui: &mut egui::Ui, api: &Arc<PitCrewApiClient>, store: &LocalTelemetryStore) {
        if !api.is_logged_in() {
            style::label(ui, L::get("ui.paddock.login_first"), 11., white(0x60));
            return;
        }
        self.restore_filter(store);
        if let Some(rx) = &self.request {
            let reply = match rx.try_recv() {
                Ok(value) => Some(value),
                Err(mpsc::TryRecvError::Disconnected) => {
                    Some(Answer::Error("ui.paddock.load_failed"))
                }
                Err(mpsc::TryRecvError::Empty) => None,
            };
            if let Some(reply) = reply {
                self.request = None;
                if let Some(next) = self.apply(reply) {
                    self.start(api, next);
                }
            }
        }
        let mut action = None;
        if !self.requested && self.request.is_none() {
            self.requested = true;
            action = Some(Action::Load(self.following));
        }
        let busy = self.request.is_some();

        // The heading, with Everyone / Following on the right
        ui.horizontal(|ui| {
            style::bold(ui, L::get("x.community_drivers"), 12., GOLD);
            if busy {
                ui.spinner();
            }
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                ui.spacing_mut().item_spacing.x = 6.;
                if style::chip(ui, &L::get("ui.paddock.filter_following"), self.following) && !self.following && !busy {
                    action = self.select_filter(store, true);
                }
                if style::chip(ui, &L::get("ui.paddock.filter_all"), !self.following) && self.following && !busy {
                    action = self.select_filter(store, false);
                }
            });
        });
        ui.add_space(8.);
        egui::Frame::new().fill(white(0x15)).corner_radius(8).inner_margin(egui::Margin::symmetric(10, 8)).show(ui, |ui| {
            ui.add(
                egui::TextEdit::singleline(&mut self.search)
                    .hint_text(L::get("ui.social.search"))
                    .frame(false)
                    .text_color(Color32::WHITE)
                    .font(egui::FontId::proportional(11.))
                    .desired_width(f32::INFINITY),
            );
        });
        ui.add_space(10.);
        if let Some(key) = self.status {
            style::label(ui, L::get(key), 11., white(0x60));
        }

        let search = self.search.trim().to_lowercase();
        let own = api.user_id();
        let mut visible = false;
        for row in &self.posts {
            let post = id(row, "id");
            let user = id(row, "user_id");
            let body = text(row, "body");
            let is_coach = text(row, "author_type") == "coach";
            let (name, role, color) = if is_coach {
                let (name, key, color) = coach(text(row, "coach_name"));
                (name.to_owned(), if key.is_empty() { "PitCrew".to_owned() } else { L::get(key) }, color)
            } else {
                let name = match text(row, "author_name") {
                    "" => L::get("ui.bet.col_driver"),
                    n => n.to_owned(),
                };
                (name, L::get("ui.bet.col_driver"), DRIVER)
            };
            if !search.is_empty() && !name.to_lowercase().contains(&search) && !body.to_lowercase().contains(&search) {
                continue;
            }
            visible = true;
            let followable = !is_coach && user > 0 && Some(user) != own;
            let card = egui::Frame::new()
                .fill(white(0x15))
                .corner_radius(12)
                .inner_margin(egui::Margin { left: 27, right: 14, top: 12, bottom: 12 })
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    // The header: avatar, name, role · when. A click on it shows Follow.
                    let header = ui.horizontal(|ui| {
                        style::avatar(ui, &name, color, 36.);
                        ui.add_space(4.);
                        ui.vertical(|ui| {
                            ui.spacing_mut().item_spacing.y = 0.;
                            style::bold(ui, name.clone(), 13., Color32::WHITE);
                            let when = row["scheduled_at"].as_str().filter(|s| !s.is_empty()).unwrap_or_else(|| text(row, "created_at"));
                            style::label(ui, format!("{role} · {}", style::moment(when)), 10., white(0x60));
                        });
                    });
                    if followable {
                        let click = ui.interact(header.response.rect, ui.id().with(("paddock-open", post)), egui::Sense::click());
                        if click.on_hover_cursor(egui::CursorIcon::PointingHand).clicked() {
                            self.opened = if self.opened == Some(post) { None } else { Some(post) };
                        }
                    }
                    ui.add_space(8.);
                    style::label(ui, body, 13., white(0xC0));
                    ui.add_space(8.);

                    // ♥ 2  💬 3: only what is there
                    let likes = id(row, "like_count");
                    let count = id(row, "comment_count");
                    if likes > 0 || count > 0 {
                        ui.horizontal(|ui| {
                            if likes > 0 {
                                style::label(ui, format!("♥ {likes}"), 11., RED);
                            }
                            if count > 0 {
                                if likes > 0 {
                                    ui.add_space(12.);
                                }
                                style::label(ui, format!("💬 {count}"), 11., white(0x60));
                            }
                        })
                        .response
                        .on_hover_text(L::get_args("ui.paddock.likes_comments", &[likes.into(), count.into()]));
                    }

                    // Like, Comments, Follow
                    ui.add_space(6.);
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 18.;
                        let liked = row["user_liked"].as_bool() == Some(true) || id(row, "user_liked") > 0;
                        let like = format!("{} {}", if liked { "♥" } else { "♡" }, L::get("ui.paddock.like"));
                        let caption = if liked { style::text(like, 11., RED).strong() } else { style::text(like, 11., white(0x60)) };
                        if ui.add(egui::Label::new(caption).selectable(false).sense(egui::Sense::click()))
                            .on_hover_cursor(egui::CursorIcon::PointingHand)
                            .clicked()
                            && !busy
                        {
                            action = Some(Action::Like(post));
                        }
                        if style::flat(ui, L::get("ui.paddock.comments"), 11., white(0x60)).clicked() {
                            if self.replying == Some(post) {
                                self.replying = None;
                            } else {
                                self.replying = Some(post);
                                if self.comments.get(&post).is_none_or(Option::is_none) && !busy {
                                    action = Some(Action::Comments(post));
                                }
                            }
                        }
                        if followable && self.opened == Some(post) {
                            if let Some(relations) = &self.relations {
                                let relation = relations.get(&user).map(String::as_str).unwrap_or_default();
                                if matches!(relation, "" | "following") {
                                    let following = relation == "following";
                                    let first = name.split_whitespace().next().unwrap_or(&name).to_owned();
                                    let (label, color) = if following {
                                        (L::get("ui.paddock.following"), TEAL)
                                    } else {
                                        (L::get_args("ui.paddock.follow", &[first.into()]), YELLOW)
                                    };
                                    if style::flat(ui, label, 11., color).clicked() && !busy {
                                        action = Some(Action::Follow(user, following));
                                    }
                                }
                            }
                        }
                    });

                    // The replies under the post; the box to reply in under them when Comments is open
                    let open = self.replying == Some(post);
                    match self.comments.get(&post) {
                        Some(Some(list)) if !list.is_empty() || open => {
                            ui.add_space(8.);
                            if list.is_empty() {
                                style::label(ui, L::get("ui.paddock.no_comments"), 11., white(0x60));
                                ui.add_space(6.);
                            }
                            for c in list {
                                comment(ui, c);
                            }
                        }
                        Some(None) if count > 0 || open => {
                            ui.add_space(8.);
                            style::label(ui, L::get("ui.paddock.comments_failed"), 11., white(0x60));
                        }
                        _ => {}
                    }
                    if open {
                        style::label(ui, L::get("ui.paddock.reply_hint"), 10., white(0x60));
                        ui.add_space(4.);
                        let draft = self.drafts.entry(post).or_default();
                        egui::Frame::new()
                            .fill(white(0x20))
                            .stroke(egui::Stroke::new(1.0_f32, white(0x18)))
                            .corner_radius(3)
                            .inner_margin(egui::Margin::symmetric(8, 6))
                            .show(ui, |ui| {
                                ui.add(
                                    egui::TextEdit::multiline(draft)
                                        .frame(false)
                                        .text_color(Color32::WHITE)
                                        .font(egui::FontId::proportional(12.))
                                        .char_limit(1000)
                                        .desired_rows(2)
                                        .desired_width(f32::INFINITY),
                                );
                            });
                        ui.add_space(4.);
                        if style::flat(ui, L::get("ui.paddock.reply_send"), 11., TEAL).clicked() && !busy && !draft.trim().is_empty() {
                            action = Some(Action::Reply(post, draft.trim().into()));
                        }
                        if self.failed_reply == Some(post) {
                            ui.add_space(4.);
                            style::label(ui, L::get("ui.paddock.reply_failed"), 10., YELLOW);
                        }
                    }
                });
            // The writer's colour along the left edge
            let r = card.response.rect;
            ui.painter().rect_filled(
                egui::Rect::from_min_max(egui::pos2(r.left() + 14., r.top() + 12.), egui::pos2(r.left() + 17., r.bottom() - 12.)),
                2,
                color,
            );
            ui.add_space(10.);
        }
        if !visible && !busy && self.status.is_none() && self.requested {
            style::label(
                ui,
                L::get(if self.following { "ui.paddock.empty_following" } else { "ui.paddock.empty" }),
                11.,
                white(0x60),
            );
        }
        if busy {
            ui.ctx().request_repaint_after(std::time::Duration::from_millis(100));
        }
        if let Some(job) = action {
            if self.request.is_none() {
                self.status = None;
                self.start(api, job);
            }
        }
    }
}

/// One reply: a small disc in the writer's colour, then the name in teal, when, and the text in a bubble.
fn comment(ui: &mut egui::Ui, c: &Value) {
    let coach_name = text(c, "coach_name");
    let (who, color) = if coach_name.is_empty() {
        (match text(c, "author_name") { "" => "?".to_owned(), n => n.to_owned() }, DRIVER)
    } else {
        let (name, _, color) = coach(coach_name);
        let name = if name == "PitCrew" {
            let mut chars = coach_name.chars();
            chars.next().map(|f| f.to_uppercase().collect::<String>() + chars.as_str()).unwrap_or_default()
        } else {
            name.to_owned()
        };
        (name, color)
    };
    ui.horizontal_top(|ui| {
        style::avatar(ui, &who, color, 28.);
        ui.add_space(2.);
        egui::Frame::new().fill(white(0x0A)).corner_radius(10).inner_margin(egui::Margin::symmetric(12, 8)).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.vertical(|ui| {
                ui.spacing_mut().item_spacing.y = 1.;
                ui.horizontal(|ui| {
                    ui.add(egui::Label::new(style::text(who.clone(), 12., TEAL).strong()).selectable(false));
                    style::label(ui, style::moment(text(c, "created_at")), 10., white(0x60));
                });
                style::label(ui, text(c, "body"), 12., white(0xC0));
            });
        });
    });
    ui.add_space(8.);
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn ambiguous_toggles_reread_and_failed_comments_keep_the_draft() {
        let mut page = Paddock {
            following: true,
            ..Default::default()
        };
        page.drafts.insert(5, "race".into());
        assert!(matches!(
            page.apply(Answer::Uncertain),
            Some(Action::Load(true))
        ));
        assert!(page.apply(Answer::ReplyFailed(5)).is_none());
        assert_eq!(page.drafts[&5], "race");
        assert_eq!(page.failed_reply, Some(5));
        assert!(matches!(
            page.apply(Answer::Posted(5, "race".into())),
            Some(Action::Comments(5))
        ));
        assert!(!page.drafts.contains_key(&5));
        assert_eq!(page.failed_reply, None);
        page.drafts.insert(5, "a second reply".into());
        page.apply(Answer::Posted(5, "race".into()));
        assert_eq!(page.drafts[&5], "a second reply");
    }

    #[test]
    fn filter_is_saved_per_profile_and_counts_follow_the_fetched_comments() {
        let home = tempfile::tempdir().unwrap();
        let other = tempfile::tempdir().unwrap();
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(home.path().to_str()));
        let mut page = Paddock::default();
        page.restore_filter(&store);
        assert!(!page.following);
        assert!(matches!(page.select_filter(&store, true), Some(Action::Load(true))));
        let mut reopened = Paddock::default();
        reopened.restore_filter(&store);
        assert!(reopened.following);
        let guest = LocalTelemetryStore::new();
        assert!(guest.initialize(other.path().to_str()));
        let mut isolated = Paddock::default();
        isolated.restore_filter(&guest);
        assert!(!isolated.following);
        reopened.apply(Answer::Feed(vec![json!({"id":4, "comment_count":5})], None,
            BTreeMap::from([(4, Some(vec![json!({"id":7})]))])));
        assert_eq!(reopened.posts[0]["comment_count"], 1);
    }
}
