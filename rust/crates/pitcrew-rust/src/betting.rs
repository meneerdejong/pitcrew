mod markets;
use crate::championship::look::{self, line, muted, normal, white, PURPLE, TEAL, YELLOW};
use eframe::egui;
use markets::*;
use pitcrew_services::{api::PitCrewApiClient, phrases::L, storage::dotnet::DateTime};
use serde_json::Value;
use std::{
    path::Path,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
    thread::{self, JoinHandle},
    time::Duration,
};

#[derive(Default, PartialEq, Eq, Clone, Copy)]
enum Tab {
    #[default]
    Open,
    Mine,
    Wallet,
    Rank,
    Refunds,
}
/// What the running job does, so its panel can say it is loading while the rest stays visible.
#[derive(Default, PartialEq, Eq, Clone, Copy)]
enum Job {
    #[default]
    List,
    Odds,
    Write,
}
enum Data {
    Open(Vec<Value>, Vec<Value>, Option<String>),
    Odds(Book, Value),
    Mine(Vec<Value>, String),
    Wallet(Value),
    Rank(Vec<Value>),
    Refunds(Vec<Value>, i32, bool),
    Written(String),
}
enum Draft {
    Pick(Pick),
    Refund(Value, String),
}
#[derive(Default)]
pub(crate) struct Betting {
    visible: bool,
    tab: Tab,
    loaded: bool,
    job: Option<JoinHandle<Result<Data, String>>>,
    what: Job,
    cancel: Arc<AtomicBool>,
    titles: Vec<Value>,
    races: Vec<Value>,
    offers: Option<(Book, Value)>,
    balance: Option<String>,
    list: Vec<Value>,
    wallet: Value,
    review: String,
    cursor: i32,
    stake: String,
    pending: bool,
    draft: Option<Draft>,
    status: Option<String>,
}
type Api = Arc<PitCrewApiClient>;
impl Betting {
    fn poll(&mut self) {
        if self.job.as_ref().is_none_or(|j| !j.is_finished()) {
            return;
        }
        let result = self
            .job
            .take()
            .unwrap()
            .join()
            .unwrap_or_else(|_| Err(L::get("ui.bet.no_answer")));
        if self.cancel.load(Ordering::Acquire) {
            self.loaded = false;
            return;
        }
        match result {
            Ok(Data::Open(t, r, b)) => {
                self.titles = t;
                self.races = r;
                self.balance = b;
            }
            Ok(Data::Odds(book, data)) => {
                self.offers = Some((book, data));
            }
            Ok(Data::Mine(rows, token)) => {
                self.list = rows;
                self.pending = !token.is_empty();
                self.review = token;
            }
            Ok(Data::Wallet(data)) => {
                self.balance = Some(field(&data, "balance"));
                self.wallet = data;
            }
            Ok(Data::Rank(v)) => self.list = v,
            Ok(Data::Refunds(v, next, append)) => {
                if !append {
                    self.list.clear();
                }
                self.list.extend(v);
                self.cursor = next;
            }
            Ok(Data::Written(message)) => {
                self.status = Some(message);
                self.loaded = false;
                self.offers = None;
            }
            Err(message) => self.status = Some(message),
        }
    }
    fn start(
        &mut self,
        api: &Api,
        folder: &Path,
        what: Job,
        job: impl FnOnce(&PitCrewApiClient, &Path, &dyn Fn() -> bool) -> Result<Data, String>
            + Send
            + 'static,
    ) {
        let Some(id) = api.user_id().filter(|id| {
            *id > 0
                && api.is_logged_in()
                && folder.ends_with(Path::new("Users").join(id.to_string()))
        }) else {
            return;
        };
        if self.job.is_some() {
            return;
        }
        self.cancel = Default::default();
        self.what = what;
        let (cancel, api, path) = (
            self.cancel.clone(),
            api.clone(),
            folder.join("betting-pending"),
        );
        self.job = Some(thread::spawn(move || {
            let current = || {
                !cancel.load(Ordering::Acquire) && api.is_logged_in() && api.user_id() == Some(id)
            };
            if !current() {
                return Err(L::get("ui.sync.cancelled"));
            }
            job(&api, &path, &current)
        }));
    }
    pub fn hidden(&mut self) {
        if self.visible {
            self.visible = false;
            self.cancel.store(true, Ordering::Release);
            self.draft = None;
            self.offers = None;
            self.loaded = false;
            self.review.clear();
        }
        self.poll();
    }
    pub fn suspend(&mut self) -> bool {
        self.hidden();
        self.job.is_none()
    }
    fn load(&mut self, api: &Api, folder: &Path, after: i32) {
        if !api.is_logged_in()
            || !api.user_id().is_some_and(|id| {
                id > 0 && folder.ends_with(Path::new("Users").join(id.to_string()))
            })
        {
            return;
        }
        let tab = self.tab;
        self.loaded = true;
        self.review.clear();
        if after == 0 {
            self.list.clear();
        }
        if tab == Tab::Open {
            self.titles.clear();
            self.races.clear();
            self.offers = None;
            self.pending = token(&folder.join("betting-pending")).map_or(true, |t| !t.is_empty());
        }
        self.start(api, folder, Job::List, move |api, path, current| {
            let at =|suffix: &str, key: &str| {
                if !current() {
                    return Err(L::get("ui.sync.cancelled"));
                }
                get(api, suffix, key)
            };
            let array = |root: &Value, name: &str, key: &str| {
                rows(root, name)
                    .map(<[Value]>::to_vec)
                    .ok_or_else(|| L::get(key))
            };
            match tab {
                Tab::Open => {
                    let cs = at(
                        "/api/betting/championships?status=open",
                        "ui.bet.champs_failed",
                    )?;
                    let rs = at("/api/betting/races?status=open", "ui.bet.no_answer")?;
                    let (t, r) = subjects(&cs, &rs, DateTime::utc_now())
                        .ok_or_else(|| L::get("ui.bet.no_answer"))?;
                    let balance = at("/api/betting/wallet", "ui.bet.wallet_failed")
                        .ok()
                        .map(|w| field(&w, "balance"));
                    Ok(Data::Open(t, r, balance))
                }
                Tab::Mine => {
                    let review = token(path)?;
                    let root = at("/api/betting/bets", "ui.bet.bets_failed")?;
                    Ok(Data::Mine(
                        array(&root, "bets", "ui.bet.bets_failed")?,
                        review,
                    ))
                }
                Tab::Wallet => Ok(Data::Wallet(at(
                    "/api/betting/wallet",
                    "ui.bet.wallet_failed",
                )?)),
                Tab::Rank => Ok(Data::Rank(array(
                    &at("/api/betting/leaderboard", "ui.bet.ranking_failed")?,
                    "leaderboard",
                    "ui.bet.ranking_failed",
                )?)),
                Tab::Refunds => {
                    let root = at(
                        &format!("/api/championship/secure/refundable-books?after={after}"),
                        "ui.refund.load_failed",
                    )?;
                    if root["success"] != true {
                        return Err(L::get("ui.refund.load_failed"));
                    }
                    Ok(Data::Refunds(
                        array(&root, "books", "ui.refund.load_failed")?,
                        int(&root, "next_after"),
                        after > 0,
                    ))
                }
            }
        });
    }
    /// DASH TAB 9 (C# DashContent7): the sub-tab bar with the balance on the right, then the page of the chosen sub-tab.
    pub fn ui(&mut self, ui: &mut egui::Ui, api: &Api, folder: &Path) {
        let logged_in = api.is_logged_in();
        if logged_in {
            self.visible = true;
            self.poll();
            if !self.loaded && self.job.is_none() {
                self.load(api, folder, 0);
            }
        } else {
            self.hidden();
        }
        if self.job.is_some() {
            ui.ctx().request_repaint_after(Duration::from_millis(100));
        }
        egui::Frame::new().inner_margin(egui::Margin::same(15)).show(ui, |ui| {
            ui.set_width(ui.available_width());
            self.header(ui, api, folder, logged_in);
            ui.add_space(10.);
            if let Some(s) = &self.status {
                look::label(ui, s.clone(), 11., TEAL);
                ui.add_space(6.);
            }
            look::card(white(0x08), 8, 12, 12).show(ui, |ui| {
                ui.set_width(ui.available_width());
                match self.tab {
                    Tab::Open => self.open(ui, api, folder, logged_in),
                    Tab::Mine => self.mine(ui, folder, logged_in),
                    Tab::Wallet => self.funds(ui, logged_in),
                    Tab::Rank => self.ranking(ui, logged_in),
                    Tab::Refunds => self.refunds(ui, api, folder, logged_in),
                }
            });
        });
    }
    /// The sub-tabs (C# BetSubTab*; the refunds are the Rust build's own) and BetBalanceLabel.
    fn header(&mut self, ui: &mut egui::Ui, api: &Api, folder: &Path, logged_in: bool) {
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 4.;
            let idle = self.job.is_none();
            ui.add_enabled_ui(idle, |ui| {
                for (tab, key) in [
                    (Tab::Open, "x.races_titles"),
                    (Tab::Mine, "x.my_bets"),
                    (Tab::Wallet, "x.balance"),
                    (Tab::Rank, "x.ranking"),
                    (Tab::Refunds, "ui.refund.title"),
                ] {
                    if look::sub_tab(ui, &L::get(key), tab == self.tab) {
                        self.tab = tab;
                        self.draft = None;
                        self.status = None;
                        self.load(api, folder, 0);
                    }
                }
            });
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                let balance = match (&self.balance, logged_in) {
                    (Some(b), true) => L::get_args(
                        "ui.bet.balance",
                        &[b.parse::<f64>().map_or_else(|_| b.clone(), |v| look::number(v, "N2")).into()],
                    ),
                    (None, true) => L::get("x.balance_2"),
                    _ => L::get("ui.bet.balance_none"),
                };
                look::bold(ui, balance, 12., TEAL);
            });
        });
    }
    /// Is the list of this sub-tab being read?
    fn listing(&self) -> bool {
        self.job.is_some() && self.what == Job::List
    }
    /// The title of a sub-tab's card and, instead of its list, why there is none yet.
    fn title(&self, ui: &mut egui::Ui, key: &str, color: egui::Color32, logged_in: bool) -> bool {
        look::bold(ui, L::get(key), 14., color);
        ui.add_space(10.);
        if !logged_in {
            line(ui, L::get("ui.bet.login_needed"), muted(), 11., false);
            return false;
        }
        if self.listing() {
            line(ui, L::get("x.loading"), muted(), 11., false);
            return false;
        }
        true
    }

    // ─── races & titles ───────────────────────────────────────────────────

    /// A race's name in the lists: its track, or the championship it belongs to (C# RaceTrackName).
    fn race_name(race: &Value) -> String {
        ["track", "season_name", "car_class"]
            .iter()
            .map(|k| field(race, k))
            .find(|n| !n.is_empty() && n != "unknown")
            .unwrap_or_else(|| L::get("ui.bet.unknown"))
    }
    /// A subject in the list: two lines, left aligned, red when chosen (C# SubjectButton).
    fn subject(ui: &mut egui::Ui, caption: String, selected: bool, salt: (bool, i32)) -> bool {
        let slot = ui.painter().add(egui::Shape::Noop);
        let inner = egui::Frame::new().inner_margin(egui::Margin::symmetric(8, 5)).show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.add(egui::Label::new(look::text(caption, 11., normal())).selectable(false));
        });
        let rect = inner.response.rect;
        let response = ui
            .interact(rect, ui.id().with(("bet-subject", salt)), egui::Sense::click())
            .on_hover_cursor(egui::CursorIcon::PointingHand);
        let fill = if selected {
            look::alpha(look::RED, 0x30)
        } else if response.hovered() {
            white(0x10)
        } else {
            egui::Color32::TRANSPARENT
        };
        ui.painter().set(slot, egui::Shape::rect_filled(rect, 3., fill));
        response.clicked()
    }
    fn open(&mut self, ui: &mut egui::Ui, api: &Api, folder: &Path, logged_in: bool) {
        let mut clicked = None;
        ui.horizontal_top(|ui| {
            ui.spacing_mut().item_spacing.x = 0.;
            let left = 280f32.min(ui.available_width() * 0.45);
            ui.allocate_ui_with_layout(egui::vec2(left, 0.), egui::Layout::top_down(egui::Align::Min), |ui| {
                ui.set_width(left);
                look::bold(ui, L::get("x.open_races"), 12., TEAL);
                ui.add_space(8.);
                if !logged_in {
                    look::label(ui, L::get("ui.bet.login_needed"), 11., muted());
                    return;
                }
                if self.listing() {
                    line(ui, L::get("x.loading"), muted(), 11., false);
                    return;
                }
                if self.pending {
                    look::label(ui, L::get("ui.bet.result_unknown"), 10., YELLOW);
                    ui.add_space(4.);
                }
                if self.titles.is_empty() && self.races.is_empty() {
                    look::label(ui, L::get("ui.bet.nothing_open"), 11., muted());
                    return;
                }
                let chosen = self.offers.as_ref().map(|(book, _)| *book);
                if !self.titles.is_empty() {
                    line(ui, L::get("ui.bet.championships_header"), YELLOW, 10., true);
                    for c in &self.titles {
                        let id = int(c, "id");
                        let (done, total) = (int(c, "rounds_done"), int(c, "rounds_total"));
                        let progress = if total > 0 {
                            L::get_args("ui.bet.progress_done_of", &[done.into(), total.into()])
                        } else {
                            L::get_args("ui.bet.rounds_driven", &[done.into()])
                        };
                        let mut name = field(c, "name");
                        if name.is_empty() {
                            name = L::get("ui.bet.championship");
                        }
                        let caption = format!(
                            "\u{1F3C6}  {name}\n{}",
                            L::get_args(
                                "ui.bet.champ_line",
                                &[
                                    field(c, "owner").into(),
                                    progress.into(),
                                    int(c, "entrants").into(),
                                    int(c, "bets").into()
                                ]
                            )
                        );
                        let book = Book { id, title: true };
                        if Self::subject(ui, caption, chosen == Some(book), (true, id)) {
                            clicked = Some(book);
                        }
                    }
                }
                if !self.races.is_empty() {
                    if !self.titles.is_empty() {
                        ui.add_space(8.);
                    }
                    line(ui, L::get("ui.bet.single_races_header"), TEAL, 10., true);
                    for r in &self.races {
                        let id = int(r, "id");
                        let caption = format!(
                            "R{}  {}\n{}",
                            int(r, "round_number"),
                            Self::race_name(r),
                            L::get_args(
                                "ui.bet.race_line",
                                &[field(r, "owner").into(), int(r, "entrants").into(), int(r, "bets").into()]
                            )
                        );
                        let book = Book { id, title: false };
                        if Self::subject(ui, caption, chosen == Some(book), (false, id)) {
                            clicked = Some(book);
                        }
                    }
                }
            });
            ui.add_space(12.);
            let width = ui.available_width();
            ui.allocate_ui_with_layout(egui::vec2(width, 0.), egui::Layout::top_down(egui::Align::Min), |ui| {
                ui.set_width(width);
                self.odds(ui, api, folder, logged_in);
            });
        });
        if let Some(book) = clicked.filter(|_| self.job.is_none()) {
            self.offers = None;
            self.draft = None;
            self.start(api, folder, Job::Odds, move |api, _, _| {
                let err = if book.title {
                    "ui.bet.odds_failed_title"
                } else {
                    "ui.bet.odds_failed"
                };
                let data = get(api, &book.path(), err)?;
                if rows(&data, if book.title { "standings" } else { "entrants" })
                    .is_none_or(|r| r.is_empty())
                {
                    return Err(L::get(err));
                }
                Ok(Data::Odds(book, data))
            });
        }
    }
    /// The odds panel (C# BetOddsTitle and BetOddsPanel): the stake, then per driver a price per market.
    fn odds(&mut self, ui: &mut egui::Ui, api: &Api, folder: &Path, logged_in: bool) {
        let title = match &self.offers {
            Some((book, data)) if book.title => {
                let b = &data["championship"];
                let mut name = field(b, "name");
                if name.is_empty() {
                    name = L::get("ui.bet.championship");
                }
                let total = int(b, "rounds_total");
                if total > 0 {
                    L::get_args("ui.bet.odds_title", &[name.into(), int(b, "rounds_done").into(), total.into()])
                } else {
                    name
                }
            }
            Some((_, data)) => {
                let race = &data["race"];
                format!(
                    "{} — {}",
                    L::get_args("ui.bet.round_title", &[int(race, "round_number").into()]),
                    Self::race_name(race)
                )
            }
            None => L::get("x.select_a_race_or_championship"),
        };
        look::bold(ui, title, 12., YELLOW);
        ui.add_space(8.);
        if !logged_in {
            line(ui, L::get("x.nothing_selected_yet"), muted(), 11., false);
            return;
        }
        if self.job.is_some() && self.what != Job::List {
            line(ui, L::get("x.loading"), muted(), 11., false);
            return;
        }
        if matches!(self.draft, Some(Draft::Pick(_))) {
            self.confirm(ui, api, folder);
            return;
        }
        let Some((book, offers)) = &self.offers else {
            line(ui, L::get("x.nothing_selected_yet"), muted(), 11., false);
            return;
        };
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 6.;
            ui.add(egui::Label::new(look::text(L::get("ui.bet.stake_label"), 11., muted())).selectable(false));
            let id = ui.id().with("stake");
            if self.stake.is_empty() && !ui.ctx().memory(|m| m.has_focus(id)) {
                self.stake = "10".into();
            }
            ui.add(
                egui::TextEdit::singleline(&mut self.stake)
                    .id(id)
                    .desired_width(70.)
                    .char_limit(16)
                    .font(egui::FontId::proportional(11.)),
            );
            ui.add(egui::Label::new(look::text(L::get("ui.bet.stake_hint"), 10., muted())).selectable(false));
        });
        ui.add_space(8.);
        let header = if book.title {
            format!(
                "{}{}{}{}{}",
                look::left(&L::get("ui.bet.col_driver"), 22),
                look::right(&L::get("ui.bet.col_pts"), 6),
                look::right(&L::get("ui.bet.col_title"), 8),
                look::right("Top-3", 9),
                look::right("Top-10", 9)
            )
        } else {
            format!(
                "{}{}{}{}",
                look::left(&L::get("ui.bet.col_driver"), 24),
                look::right(&L::get("ui.bet.col_win"), 8),
                look::right(&L::get("ui.bet.col_podium"), 9),
                look::right(&L::get("ui.bet.col_points"), 9)
            )
        };
        line(ui, header, muted(), 10., true);
        let fixed = |ui: &mut egui::Ui, width: f32, add: &mut dyn FnMut(&mut egui::Ui)| {
            ui.allocate_ui_with_layout(egui::vec2(width, 20.), egui::Layout::left_to_right(egui::Align::Center), |ui| {
                ui.set_width(width);
                add(ui);
            });
        };
        let mut pick = None;
        for entry in rows(offers, if book.title { "standings" } else { "entrants" }).unwrap_or_default() {
            let name = field(entry, "name");
            let driver = field(entry, "driver_ref");
            if driver.is_empty() {
                continue;
            }
            let player = matches!(field(entry, "is_player").as_str(), "1" | "ja" | "true") || entry["is_player"] == true;
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 0.;
                let mut t = look::text(name.clone(), 11., if player { YELLOW } else { normal() });
                if player {
                    t = t.strong();
                }
                fixed(ui, if book.title { 140. } else { 170. }, &mut |ui| {
                    ui.add(egui::Label::new(t.clone()).truncate().selectable(false));
                });
                if book.title {
                    fixed(ui, 40., &mut |ui| {
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            ui.add_space(6.);
                            ui.add(
                                egui::Label::new(look::text(int(entry, "points_scored").to_string(), 11., muted()))
                                    .selectable(false),
                            );
                        });
                    });
                }
                for k in ["win", "podium", "points"] {
                    let odds = number(entry, &format!("{k}_odds"));
                    ui.add_space(2.);
                    let caption = if odds > 0. { format!("{odds:.2}") } else { "—".into() };
                    let clicked = ui
                        .scope(|ui| {
                            ui.spacing_mut().button_padding = egui::vec2(2., 2.);
                            ui.add_enabled(
                                !self.pending && odds > 0.,
                                egui::Button::new(look::text(caption, 11., TEAL))
                                    .fill(white(0x18))
                                    .stroke(egui::Stroke::NONE)
                                    .min_size(egui::vec2(62., 0.)),
                            )
                        })
                        .inner
                        .on_hover_cursor(egui::CursorIcon::PointingHand)
                        .clicked();
                    ui.add_space(2.);
                    if clicked {
                        pick = Some((driver.clone(), name.clone(), k, odds));
                    }
                }
            });
        }
        if let Some((driver, name, market, odds)) = pick {
            if let Some(stake) = stake(&self.stake) {
                self.draft = Some(Draft::Pick(Pick { book: *book, driver, name, market, odds, stake }));
            } else {
                self.status = Some(L::get("ui.bet.invalid_stake"));
            }
        }
    }
    /// The question before a bet or a refund goes to the server (the C# placed the bet at once and then showed a box).
    fn confirm(&mut self, ui: &mut egui::Ui, api: &Api, folder: &Path) {
        let allowed = match self.draft.as_mut().unwrap() {
            Draft::Pick(p) => {
                look::bold(
                    ui,
                    format!(
                        "{} {} · {} · {} · {:.2}",
                        L::get("ui.bet.stake_label"),
                        p.stake,
                        p.name,
                        L::get(market(p.book.title, p.market)),
                        p.odds
                    ),
                    11.,
                    egui::Color32::WHITE,
                );
                look::label(ui, L::get("ui.bet.odds_may_change"), 10., muted());
                true
            }
            Draft::Refund(b, reason) => {
                look::bold(ui, refund_title(b), 11., egui::Color32::WHITE);
                look::label(ui, L::get("ui.refund.warning"), 10., YELLOW);
                ui.add(
                    egui::TextEdit::multiline(reason)
                        .hint_text(L::get("ui.refund.reason"))
                        .char_limit(255),
                );
                !reason.trim().is_empty()
            }
        };
        ui.add_space(6.);
        let label = if matches!(self.draft, Some(Draft::Pick(_))) {
            "ui.linux.continue"
        } else {
            "ui.refund.confirm"
        };
        let mut go = false;
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 6.;
            go = look::red(ui, L::get(label), allowed).clicked();
            if look::button(ui, L::get("x.cancel"), 11., white(0x18), white(0xA0), (12., 6.), true).clicked() {
                self.draft = None;
            }
        });
        if !go || self.draft.is_none() {
            return;
        }
        match self.draft.take().unwrap() {
            Draft::Pick(p) => {
                self.pending = true;
                self.start(api, folder, Job::Write, move |api, path, current| {
                    place(api, path, &p, current)
                        .map(|payout| Data::Written(L::get_args("ui.bet.placed", &[payout.into()])))
                });
            }
            Draft::Refund(book, reason) => self.start(api, folder, Job::Write, move |api, _, current| {
                if current() {
                    refund(api, &book, &reason).map(Data::Written)
                } else {
                    Err(L::get("ui.sync.cancelled"))
                }
            }),
        }
    }

    // ─── my bets, balance, ranking, refunds ───────────────────────────────

    fn mine(&mut self, ui: &mut egui::Ui, folder: &Path, logged_in: bool) {
        if !self.title(ui, "x.my_bets", PURPLE, logged_in) {
            return;
        }
        if !self.review.is_empty() {
            look::label(ui, L::get("ui.bet.result_unknown"), 11., YELLOW);
            if look::tinted(ui, L::get("ui.linux.continue"), YELLOW, true).clicked() {
                match acknowledge(&folder.join("betting-pending"), &self.review) {
                    Ok(()) => {
                        self.review.clear();
                        self.pending = false;
                        self.status = None;
                    }
                    Err(e) => {
                        self.status = Some(e);
                        self.review.clear();
                        self.loaded = false;
                    }
                }
            }
            ui.add_space(8.);
        }
        if self.list.is_empty() {
            line(ui, L::get("ui.bet.no_bets"), muted(), 11., false);
            return;
        }
        line(
            ui,
            format!(
                "{}{}{}{}{}{}{}",
                look::left(&L::get("ui.bet.col_driver"), 18),
                look::left(&L::get("ui.bet.col_on"), 20),
                look::left(&L::get("ui.bet.col_market"), 11),
                look::right(&L::get("ui.bet.col_stake"), 8),
                look::right(&L::get("ui.bet.col_odds"), 8),
                look::right(&L::get("ui.bet.col_status"), 8),
                look::right(&L::get("ui.bet.col_payout"), 9)
            ),
            muted(),
            10.,
            true,
        );
        for b in &self.list {
            let status = field(b, "status");
            let color = match status.as_str() {
                "won" => TEAL,
                "lost" => muted(),
                "void" => YELLOW,
                _ => normal(),
            };
            let title = b["subject"] == "championship";
            let what = if title {
                let n = field(b, "championship_name");
                if n.is_empty() {
                    L::get("ui.bet.championship")
                } else {
                    n
                }
            } else {
                let t = field(b, "track");
                format!("R{} {}", int(b, "round_number"), if t.is_empty() { "race".into() } else { t })
            };
            line(
                ui,
                format!(
                    "{}{}{}{}{}{}{}",
                    look::left(&look::trim(&field(b, "driver"), 17), 18),
                    look::left(&look::trim(&what, 19), 20),
                    look::left(&L::get(market(title, &field(b, "market"))), 11),
                    look::right(&look::number(number(b, "stake"), "N2"), 8),
                    look::right(&look::number(number(b, "odds"), "N2"), 8),
                    look::right(&status, 8),
                    look::right(&look::number(number(b, "payout"), "N2"), 9)
                ),
                color,
                11.,
                false,
            );
        }
    }
    fn funds(&self, ui: &mut egui::Ui, logged_in: bool) {
        if !self.title(ui, "x.balance_and_ledger", TEAL, logged_in) {
            return;
        }
        if !self.wallet.is_object() {
            line(ui, L::get("ui.bet.wallet_failed"), muted(), 11., false);
            return;
        }
        line(
            ui,
            L::get_args("ui.bet.balance", &[look::number(number(&self.wallet, "balance"), "N2").into()]),
            TEAL,
            13.,
            true,
        );
        let s = &self.wallet["summary"];
        if s.is_object() {
            line(
                ui,
                L::get_args("ui.bet.summary_line", &[int(s, "bets").into(), int(s, "won").into(), int(s, "open").into()]),
                muted(),
                11.,
                false,
            );
            let net = number(s, "net");
            line(
                ui,
                L::get_args(
                    "ui.bet.money_line",
                    &[
                        look::number(number(s, "staked"), "N2").into(),
                        look::number(number(s, "returned"), "N2").into(),
                        look::number(net, "N2").into(),
                    ],
                ),
                if net >= 0. { TEAL } else { look::RED },
                11.,
                false,
            );
        }
        line(ui, " ", muted(), 11., false);
        line(ui, L::get("ui.bet.ledger_header"), YELLOW, 12., true);
        for item in rows(&self.wallet, "ledger").unwrap_or_default() {
            let amount = number(item, "amount");
            line(
                ui,
                format!(
                    "{}{}{}{}",
                    look::left(&field(item, "created_at").replace('T', " "), 20),
                    look::left(&field(item, "kind"), 10),
                    look::right(&look::number(amount, "N2"), 10),
                    look::right(&look::number(number(item, "balance_after"), "N2"), 12)
                ),
                if amount >= 0. { TEAL } else { muted() },
                10.,
                false,
            );
        }
    }
    fn ranking(&self, ui: &mut egui::Ui, logged_in: bool) {
        if !self.title(ui, "x.ranking", YELLOW, logged_in) {
            return;
        }
        if self.list.is_empty() {
            line(ui, L::get("ui.bet.nobody_bet"), muted(), 11., false);
            return;
        }
        line(
            ui,
            format!(
                "{}{}{}{}{}{}",
                look::left("#", 4),
                look::left(&L::get("ui.bet.col_player"), 20),
                look::right(&L::get("ui.bet.col_balance"), 10),
                look::right(&L::get("ui.bet.col_net"), 10),
                look::right(&L::get("ui.bet.col_bets"), 10),
                look::right(&L::get("ui.bet.col_won"), 10)
            ),
            muted(),
            10.,
            true,
        );
        for (i, p) in self.list.iter().enumerate() {
            let net = number(p, "net");
            line(
                ui,
                format!(
                    "{}{}{}{}{}{}",
                    look::left(&(i + 1).to_string(), 4),
                    look::left(&field(p, "username"), 20),
                    look::right(&look::number(number(p, "balance"), "N2"), 10),
                    look::right(&look::number(net, "N2"), 10),
                    look::right(&int(p, "bets").to_string(), 10),
                    look::right(&int(p, "won").to_string(), 10)
                ),
                if net > 0. {
                    TEAL
                } else if net < 0. {
                    muted()
                } else {
                    normal()
                },
                11.,
                false,
            );
        }
    }
    /// Refunds for a round that will never be driven (the Rust build's own sub-tab, on the server's refund route).
    fn refunds(&mut self, ui: &mut egui::Ui, api: &Api, folder: &Path, logged_in: bool) {
        if !self.title(ui, "ui.refund.title", TEAL, logged_in) {
            return;
        }
        if matches!(self.draft, Some(Draft::Refund(..))) {
            if self.job.is_some() {
                line(ui, L::get("x.loading"), muted(), 11., false);
            } else {
                self.confirm(ui, api, folder);
            }
            return;
        }
        look::label(ui, L::get("ui.refund.explain"), 11., normal());
        ui.add_space(8.);
        if self.list.is_empty() {
            line(ui, L::get("ui.refund.none"), muted(), 11., false);
        }
        let mut chosen = None;
        for b in &self.list {
            look::card(white(0x08), 6, 10, 8).show(ui, |ui| {
                ui.set_width(ui.available_width());
                look::bold(ui, refund_title(b), 11., egui::Color32::WHITE);
                let wait = int(b, "wait_seconds");
                look::label(
                    ui,
                    if eligible(b) {
                        L::get("ui.refund.available")
                    } else if wait > 0 {
                        L::get_args("ui.refund.wait", &[((f64::from(wait) / 3600.).ceil() as i32).into()])
                    } else {
                        L::get("ui.refund.wait_unknown")
                    },
                    10.,
                    muted(),
                );
                ui.add_space(4.);
                if look::red(ui, L::get("ui.refund.action"), eligible(b) && self.job.is_none()).clicked() {
                    chosen = Some(b.clone());
                }
            });
            ui.add_space(6.);
        }
        if let Some(b) = chosen {
            self.draft = Some(Draft::Refund(b, String::new()));
        }
        if self.cursor > 0 && look::button(ui, L::get("ui.refund.more"), 11., white(0x18), white(0xA0), (12., 6.), self.job.is_none()).clicked() {
            self.load(api, folder, self.cursor);
        }
    }
}impl Drop for Betting {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
    }
}
fn refund_title(b: &Value) -> String {
    format!(
        "{} · R{} · {}",
        field(b, "season_name"),
        int(b, "round_number"),
        field(b, "track")
    )
}
#[cfg(test)]
mod tests;
