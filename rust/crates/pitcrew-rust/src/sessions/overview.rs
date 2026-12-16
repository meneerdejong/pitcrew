//! DASH TAB 0, the Overview (MainWindow.xaml "DASH TAB 0: Overzicht", LoadDashboardDataAsync, LoadCachedDashboard,
//! DrawOverviewRatingChart, MainWindow.SessionDelete.cs): welcome and the two rating badges, the first-ride and
//! experiment cards, four stat cards, the rating chart and the recent sessions, each with a ✕ to delete it.
use super::style::{self, argb, white, GOLD, LIGHT_BLUE, RED, TEAL};
use super::{track_name, AppTexts, Arc, LocalTelemetryStore, PostSessionAnalyzer, SessionInfo, StoreResult};
use eframe::egui::{self, Color32, RichText};
use pitcrew_services::{
    analysis::local_rating_calculator::LocalRatingCalculator, api::PitCrewApiClient, phrases::L,
};
use serde_json::Value;
use std::{
    collections::HashMap,
    sync::mpsc,
    thread,
    time::{Duration, Instant},
};

/// Called on the recording worker after closing SQLite, before it releases the profile.
pub(crate) fn rated_finish(store: &LocalTelemetryStore, id: i32) -> StoreResult<()> {
    let calculator = LocalRatingCalculator::new(store, &AppTexts);
    let analysis = PostSessionAnalyzer::new(store, &AppTexts).analyze_session(id.into())?;
    if analysis.has_data && !analysis.valid_laps.is_empty() {
        let safety = calculator.calculate_session_safety_rating(&analysis);
        let (xp, _) = calculator.calculate_session_xp(&analysis)?;
        calculator.record_finished_session(id.into(), &analysis, safety, xp)?;
    }
    Ok(())
}
#[derive(Default)]
struct Ratings {
    samples: Vec<(f32, i32, String)>,
    current: Option<(f32, i32)>,
}
#[derive(Default)]
struct Remote {
    loaded: bool,
    stats: Value,
    since: Option<String>,
    ratings: Ratings,
}
fn history(data: &Value) -> Vec<(f32, i32, String)> {
    data["history"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|r| {
            let sr = r["safety_rating"].as_f64()? as f32;
            let xp = i32::try_from(r["total_xp"].as_i64()?).ok()?;
            sr.is_finite()
                .then(|| (sr, xp, r["created_at"].as_str().unwrap_or("").into()))
        })
        .collect()
}
fn remote(api: &PitCrewApiClient) -> Remote {
    let stats = api.get_stats().unwrap_or_default();
    let since = api.get_profile().and_then(|v| {
        v["member_since"]
            .as_str()
            .map(|s| s.chars().take(7).collect())
    });
    let current = api
        .get_ratings()
        .map(|r| (r.safety_rating as f32, r.total_xp));
    let samples = api
        .get_rating_history()
        .map_or_else(Vec::new, |v| history(&v));
    Remote {
        loaded: true,
        stats,
        since,
        ratings: Ratings { samples, current },
    }
}

/// What the driver did on the Overview.
pub(super) enum Action {
    None,
    /// Open this session on Jack's tab, with its track and car chosen above.
    Open(i32),
    OpenCloud(i32),
    AskDelete(i32),
    CancelDelete,
    Delete(i32),
}

#[derive(Default)]
pub(super) struct Overview {
    local: Ratings,
    remote: Remote,
    more: bool,
    pending: Option<mpsc::Receiver<Remote>>,
    refreshed: Option<Instant>,
}
impl Overview {
    pub fn refresh(&mut self, store: &LocalTelemetryStore) {
        let calc = LocalRatingCalculator::new(store, &AppTexts);
        self.local.samples = calc
            .get_rating_history()
            .into_iter()
            .map(|r| (r.safety_rating, r.total_xp, r.created_at))
            .collect();
        self.local.current = calc
            .get_current_ratings()
            .filter(|r| r.sessions_completed > 0)
            .map(|r| (r.safety_rating, r.total_xp));
        self.refreshed = None;
    }
    fn poll(&mut self, api: &Arc<PitCrewApiClient>, ctx: &egui::Context) {
        if self.pending.is_some() {
            if let Some(Ok(v)) = self.pending.as_ref().map(|r| r.try_recv()) {
                self.remote = v;
                self.pending = None;
            }
        } else if api.is_logged_in()
            && self
                .refreshed
                .is_none_or(|t| t.elapsed() > Duration::from_secs(60))
        {
            let (tx, rx) = mpsc::channel();
            let api = api.clone();
            let ctx = ctx.clone();
            self.pending = Some(rx);
            self.refreshed = Some(Instant::now());
            thread::spawn(move || {
                let _ = tx.send(remote(&api));
                ctx.request_repaint();
            });
        }
        if !api.is_logged_in() && self.remote.loaded {
            self.remote = Remote::default();
        }
    }
    #[allow(clippy::too_many_arguments)]
    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        api: &Arc<PitCrewApiClient>,
        sessions: &[SessionInfo],
        cloud: &[super::selection::CloudRow],
        laps: &HashMap<i32, i32>,
        live: i32,
        confirm: Option<i32>,
        can_delete: bool,
        status: Option<&str>,
        cards: impl FnOnce(&mut egui::Ui),
    ) -> Action {
        self.poll(api, ui.ctx());
        let mut action = Action::None;
        egui::ScrollArea::vertical()
            .id_salt("dash-overview")
            .auto_shrink([false, false])
            .show(ui, |ui| {
                egui::Frame::new().inner_margin(15).show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    self.welcome(ui, api);
                    ui.add_space(12.);
                    cards(ui);
                    self.stats(ui, api, sessions, laps);
                    ui.add_space(12.);
                    let samples = if self.remote.ratings.samples.is_empty() {
                        &self.local.samples
                    } else {
                        &self.remote.ratings.samples
                    };
                    if samples.len() > 1 {
                        style::label(ui, style::text(L::get("x.rating_progress"), 10., true, LIGHT_BLUE));
                        ui.add_space(4.);
                        style::card(ui, argb(0x08FF_FFFF), 8, (4, 4), None, None, |ui| plot(ui, samples));
                        ui.add_space(12.);
                    }
                    action = self.recent(ui, sessions, cloud, laps, live, confirm, can_delete);
                    if let Some(message) = status {
                        ui.add_space(4.);
                        style::wrapped(ui, style::text(message, 11., false, white(0xC0)));
                    }
                });
            });
        action
    }

    /// "Welcome, name!" and the line under it, with the Safety and XP badges on the right.
    fn welcome(&self, ui: &mut egui::Ui, api: &PitCrewApiClient) {
        let online = api.is_logged_in();
        let (title, sub) = match api.username().filter(|_| online) {
            Some(name) => (
                L::get_args("ui.dashboard.welcome", &[name.as_str().into()]),
                L::get(if !self.remote.loaded {
                    "ui.dashboard.loading"
                } else if self.remote.stats.is_object() {
                    "ui.dashboard.select_session"
                } else {
                    "ui.dashboard.server_unavailable"
                }),
            ),
            None => (L::get("ui.dashboard.offline_title"), L::get("ui.dashboard.offline_sub")),
        };
        let current = self.remote.ratings.current.or(self.local.current);
        ui.horizontal(|ui| {
            ui.vertical(|ui| {
                style::label(ui, style::text(title, 16., true, Color32::WHITE));
                ui.add_space(2.);
                style::label(ui, style::text(sub, 11., false, white(0x80)));
            });
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Min), |ui| {
                let xp = current.map_or_else(|| "XP: —".to_owned(), |(_, xp)| format!("XP: {xp}"));
                let safety = current.map_or_else(|| L::get("x.safety"), |(sr, _)| format!("Safety: {sr:.1}"));
                badge(ui, &xp, argb(0x20FF_D93D), GOLD);
                badge(ui, &safety, argb(0x20E6_3946), TEAL);
            });
        });
    }

    /// Sessions, kilometres, telemetry and member since; from the server when signed in, from this PC otherwise (where the
    /// C# shows the laps in the kilometre card and "Local" as the member date).
    fn stats(&self, ui: &mut egui::Ui, api: &PitCrewApiClient, sessions: &[SessionInfo], laps: &HashMap<i32, i32>) {
        let stats = &self.remote.stats;
        let values: [String; 4] = if api.is_logged_in() && stats.is_object() {
            let culture = pitcrew_services::phrases::dotnet::Culture::of(&L::lang());
            [
                stats["total_sessions"].as_i64().unwrap_or(0).to_string(),
                if stats.get("total_distance_km").is_some() {
                    let km = stats["total_distance_km"].as_f64().unwrap_or(0.).round() as i64;
                    pitcrew_services::phrases::dotnet::int_to_string(km, "N0", culture).unwrap_or_else(|_| km.to_string())
                } else {
                    "—".into()
                },
                style::short_number(stats["total_telemetry_points"].as_i64().unwrap_or(0)),
                self.remote.since.clone().unwrap_or_else(|| "—".into()),
            ]
        } else if api.is_logged_in() && !self.remote.loaded {
            ["—".into(), "—".into(), "—".into(), "—".into()]
        } else {
            [
                sessions.len().to_string(),
                sessions.iter().map(|s| i64::from(laps.get(&s.id).copied().unwrap_or(0))).sum::<i64>().to_string(),
                style::short_number(sessions.iter().map(|s| i64::from(s.record_count)).sum()),
                L::get("ui.dashboard.local"),
            ]
        };
        let keys = ["x.sessions", "ui.dashboard.km_driven", "x.telemetry", "x.member_since"];
        ui.columns(4, |cols| {
            for (i, (ui, (key, value))) in cols.iter_mut().zip(keys.into_iter().zip(values)).enumerate() {
                style::card(ui, argb(0x15FF_FFFF), 8, (12, 8), None, None, |ui| {
                    style::label(ui, style::text(L::get(key), 9., true, white(0x80)));
                    style::label(ui, style::text(value, if i == 3 { 16. } else { 22. }, true, Color32::WHITE));
                });
            }
        });
    }

    /// RECENT SESSIONS: the ten newest (all of them on "show all"), the one being recorded on top in teal.
    fn recent(
        &mut self,
        ui: &mut egui::Ui,
        sessions: &[SessionInfo],
        cloud: &[super::selection::CloudRow],
        laps: &HashMap<i32, i32>,
        live: i32,
        confirm: Option<i32>,
        can_delete: bool,
    ) -> Action {
        let mut action = Action::None;
        style::label(ui, style::text(L::get("x.recent_sessions"), 10., true, RED));
        ui.add_space(4.);
        let mut rows: Vec<_> = sessions
            .iter()
            .map(|s| (s, false, laps.get(&s.id).copied().unwrap_or_default()))
            .chain(cloud.iter().map(|r| (&r.session, true, r.laps)))
            .collect();
        rows.sort_by_key(|(s, remote, _)| std::cmp::Reverse((!remote && s.id == live && live > 0, s.started_at.ticks)));
        for &(s, remote, lap_count) in rows.iter().take(if self.more { usize::MAX } else { 10 }) {
            let is_live = !remote && live > 0 && s.id == live;
            let mut x_rect = None;
            let frame = egui::Frame::new()
                .fill(if is_live { argb(0x204E_CDC4) } else { argb(0x10FF_FFFF) })
                .stroke(if is_live { egui::Stroke::new(1.0_f32, TEAL) } else { egui::Stroke::NONE })
                .corner_radius(4)
                .inner_margin(egui::Margin::symmetric(10, 6));
            let inner = frame.show(ui, |ui| {
                ui.set_min_width(ui.available_width());
                ui.horizontal(|ui| {
                    if is_live {
                        style::label(ui, style::text(L::get("x.live"), 9., true, TEAL));
                        ui.add_space(4.);
                    }
                    style::label(ui, style::text(track_name::format(&s.track, &s.track_variation, &s.game), 11., true, Color32::WHITE));
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if remote {
                            style::label(ui, style::text("☁", 11., false, TEAL)).on_hover_text(L::get("ui.sync.on_demand_hint"));
                        } else if !is_live {
                            let x = style::label(ui, style::text("✕", 10., false, white(0x60)))
                                .on_hover_text(L::get("ui.session_delete.tooltip"));
                            x_rect = Some(x.rect.expand(4.));
                            ui.add_space(10.);
                        }
                        style::label(ui, style::text(when(s), 10., false, white(0x60)));
                        ui.add_space(12.);
                        style::label(
                            ui,
                            style::text(format!("{} {}", lap_count, L::get("x.laps_2")), 10., false, white(0x80)),
                        );
                        ui.add_space(12.);
                        style::label(ui, style::text(&s.session_type, 10., false, TEAL));
                        ui.add_space(12.);
                        style::label(ui, style::text(&s.car, 10., false, white(0x80)));
                    });
                });
            });
            let row = ui
                .interact(
                    inner.response.rect,
                    ui.id().with(("dash-session", remote, s.id)),
                    egui::Sense::click(),
                )
                .on_hover_cursor(egui::CursorIcon::PointingHand);
            if row.clicked() {
                let on_x = x_rect.zip(row.interact_pointer_pos()).is_some_and(|(r, p)| r.contains(p));
                action = if remote {
                    Action::OpenCloud(s.id)
                } else if on_x {
                    Action::AskDelete(s.id)
                } else {
                    Action::Open(s.id)
                };
            }
            if !remote && confirm == Some(s.id) && !is_live {
                style::card(ui, argb(0x14E6_3946), 4, (10, 6), Some(RED), None, |ui| {
                    style::wrapped(
                        ui,
                        style::text(
                            L::get_args(
                                "ui.session_delete.confirm",
                                &[
                                    track_name::format(&s.track, &s.track_variation, &s.game).into(),
                                    s.car.as_str().into(),
                                    when(s).into(),
                                ],
                            ),
                            11.,
                            false,
                            Color32::WHITE,
                        ),
                    );
                    ui.horizontal(|ui| {
                        if ui.button(L::get("x.cancel")).clicked() {
                            action = Action::CancelDelete;
                        }
                        if ui
                            .add_enabled(can_delete, egui::Button::new(L::get("ui.session_delete.title")))
                            .on_disabled_hover_text(L::get("ui.account.delete_session_active"))
                            .clicked()
                        {
                            action = Action::Delete(s.id);
                        }
                    });
                });
            }
            ui.add_space(3.);
        }
        if rows.len() > 10 {
            let count = cloud.len() + sessions.iter().filter(|s| s.id != live || live <= 0).count();
            let text = if self.more {
                L::get("ui.session_delete.show_fewer")
            } else {
                L::get_args("ui.session_delete.show_all", &[count.into()])
            };
            ui.add_space(4.);
            if style::label(ui, style::text(text, 10., false, TEAL))
                .interact(egui::Sense::click())
                .on_hover_cursor(egui::CursorIcon::PointingHand)
                .clicked()
            {
                self.more = !self.more;
            }
        }
        action
    }
}

/// The session's start, to the minute.
fn when(s: &SessionInfo) -> String {
    let text = s.started_at.to_seconds_text().replace('T', " ");
    text.get(..16).map_or(text.clone(), str::to_owned)
}

fn badge(ui: &mut egui::Ui, text: &str, fill: Color32, color: Color32) {
    egui::Frame::new()
        .fill(fill)
        .corner_radius(6)
        .inner_margin(egui::Margin::symmetric(10, 4))
        .outer_margin(egui::Margin::symmetric(4, 0))
        .show(ui, |ui| {
            style::label(ui, RichText::new(text).size(11.).strong().color(color));
        });
}

/// The rating chart (DrawOverviewRatingChart): 160 high, Safety Rating teal, XP a dashed purple line, the ranges below.
fn plot(ui: &mut egui::Ui, samples: &[(f32, i32, String)]) {
    let (area, response) = ui.allocate_exact_size(egui::vec2(ui.available_width(), 160.), egui::Sense::hover());
    let (pad_l, pad_r, pad_t, pad_b) = (50., 20., 20., 30.);
    let plot = egui::Rect::from_min_max(
        egui::pos2(area.left() + pad_l, area.top() + pad_t),
        egui::pos2(area.right() - pad_r, area.bottom() - pad_b),
    );
    if plot.width() <= 1. {
        return;
    }
    let (mut lo, mut hi) = samples
        .iter()
        .fold((f32::MAX, f32::MIN), |(lo, hi), (s, _, _)| (lo.min(*s), hi.max(*s)));
    if hi - lo < 0.1 {
        lo -= 1.;
        hi += 1.;
    }
    let max_xp = samples.iter().map(|r| r.1).max().unwrap_or(100).max(100);
    let painter = ui.painter_at(area);
    let sr_colour = TEAL;
    let xp_colour = Color32::from_rgb(0xA2, 0x9B, 0xFE);
    for i in 0..=4 {
        let y = plot.top() + plot.height() * i as f32 / 4.;
        painter.hline(plot.x_range(), y, egui::Stroke::new(1.0_f32, argb(0x15FF_FFFF)));
    }
    let x_at = |i: usize| plot.left() + plot.width() * i as f32 / (samples.len() - 1).max(1) as f32;
    let sr: Vec<_> = samples
        .iter()
        .enumerate()
        .map(|(i, (s, _, _))| egui::pos2(x_at(i), plot.bottom() - plot.height() * (*s - lo) / (hi - lo)))
        .collect();
    let xp: Vec<_> = samples
        .iter()
        .enumerate()
        .map(|(i, (_, x, _))| egui::pos2(x_at(i), plot.bottom() - plot.height() * *x as f32 / max_xp as f32))
        .collect();
    painter.add(egui::Shape::line(sr, egui::Stroke::new(2.0_f32, sr_colour)));
    painter.extend(egui::Shape::dashed_line(&xp, egui::Stroke::new(1.5_f32, xp_colour), 4., 3.));
    let font = egui::FontId::proportional(9.);
    let y = area.bottom() - 14.;
    painter.text(egui::pos2(area.left() + pad_l, y), egui::Align2::LEFT_TOP, format!("Safety Rating ({lo:.1} — {hi:.1})"), font.clone(), sr_colour);
    painter.text(egui::pos2(area.left() + pad_l + 200., y), egui::Align2::LEFT_TOP, format!("XP (0 — {max_xp})"), font, xp_colour);
    if let Some(mouse) = response.hover_pos() {
        let i = (((mouse.x - plot.left()) / plot.width()).clamp(0., 1.) * (samples.len() - 1) as f32).round() as usize;
        let (sr, xp, date) = &samples[i];
        response.on_hover_text(format!("{date} · Safety Rating {sr:.2} · XP {xp}"));
    }
}
#[cfg(test)]
mod tests {
    #[test]
    fn closing_a_csharp_recording_adds_its_dated_rating_once_and_reads_official_history_over_loopback(
    ) {
        use super::{AppTexts, LocalRatingCalculator, LocalTelemetryStore, PitCrewApiClient};
        use crate::profile_sync::test_server::TestServer;
        let root = tempfile::tempdir().unwrap();
        let compressed = std::fs::File::open(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/../pitcrew-services/src/analysis/testdata/analysis.db.gz"
        ))
        .unwrap();
        let mut target = std::fs::File::create(root.path().join("telemetry.db")).unwrap();
        std::io::copy(&mut flate2::read::GzDecoder::new(compressed), &mut target).unwrap();
        drop(target);
        let store = LocalTelemetryStore::new();
        assert!(store.initialize(root.path().to_str()));
        let calc = LocalRatingCalculator::new(&store, &AppTexts);
        let before = calc.get_rating_history();
        super::rated_finish(&store, 1).unwrap();
        let after = calc.get_rating_history();
        assert_eq!(after.len(), before.len() + 1);
        assert!(!after.last().unwrap().created_at.is_empty());
        let current = calc.get_current_ratings().unwrap();
        super::rated_finish(&store, 1).unwrap();
        super::rated_finish(&store, 99).unwrap();
        assert_eq!(calc.get_current_ratings().unwrap(), current);
        assert_eq!(calc.get_rating_history(), after);
        let server = TestServer::start();
        let api = PitCrewApiClient::new();
        api.set_base_url(&server.url());
        server.push(
            200,
            r#"{"user_id":42,"username":"driver","token":"test-only"}"#,
        );
        assert!(api.login("driver", "test", None).success);
        server.take();
        server.push(200, r#"{"total_sessions":2}"#);
        server.push(200, r#"{"member_since":"2025-11-09"}"#);
        server.push(200, r#"{"ratings":{"total_xp":2,"safety_rating":3.0}}"#);
        server.push(
            200,
            r#"{"history":[{"safety_rating":3.0,"total_xp":2,"created_at":"2026-03-19"}]}"#,
        );
        let data = super::remote(&api);
        assert_eq!(data.since.as_deref(), Some("2025-11"));
        assert_eq!(data.stats["total_sessions"], 2);
        assert_eq!(data.ratings.samples[0], (3., 2, "2026-03-19".into()));
        let calls = server.take();
        assert!(calls.iter().all(|q| q.method == "GET"));
        assert_eq!(calls.last().unwrap().target, "/api/ratings/history");
    }
    #[test]
    fn history_keeps_valid_server_order_and_dates() {
        let v = serde_json::json!({"history":[{"safety_rating":3.0,"total_xp":2,"created_at":"2026-02-13"},{"safety_rating":"invalid","total_xp":7},{"safety_rating":3.5,"total_xp":12}]});
        assert_eq!(
            super::history(&v),
            [(3., 2, "2026-02-13".into()), (3.5, 12, String::new())]
        );
    }
}
