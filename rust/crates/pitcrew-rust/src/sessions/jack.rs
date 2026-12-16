//! DASH TAB 1, Jack's driving metrics (MainWindow.xaml "DASH TAB 1", LoadJackControlAsync, LoadLocalCoachDataAsync): the
//! circuit and telemetry comparison, control, braking zones, Jack's advice, sector times and the corner cards, with the
//! compatible local reference laps and the server's analysis when signed in.
use super::{Arc, LocalTelemetryStore, SessionInfo, SyncLapTime};
use eframe::egui;
use pitcrew_core::coaching::{
    skill_ladder::{ControlScore, SkillLadder},
    track_corner_map::DrawnCorner,
    CornerNameCatalog, FindingKind,
};
use pitcrew_services::{
    analysis::session_corners::SessionCorners, phrases::L, storage::telemetry_models::TrackLapInfo,
};
use super::style::{self, argb, white, CYAN, GOLD, GREY, PINK, RED, SOFT_RED, TEAL};
use serde_json::Value;
use std::{collections::HashMap, sync::mpsc, thread};

pub(crate) struct Reference {
    pub session: i32,
    pub lap: SyncLapTime,
    pub caption: String,
    pub server_id: i32,
    pub car: String,
    pub kind: String,
}

fn references(
    selected: &SessionInfo,
    sessions: &[SessionInfo],
    candidates: Vec<TrackLapInfo>,
) -> Vec<Reference> {
    let compatible: HashMap<_, _> = sessions
        .iter()
        .filter(|s| {
            s.id != selected.id
                && s.track == selected.track
                && s.track_variation == selected.track_variation
                && super::selection::same_sim(&s.game, &selected.game)
        })
        .map(|s| (s.id, s))
        .collect();
    let mut result: Vec<_> = candidates
        .into_iter()
        .filter_map(|lap| {
            let session = compatible.get(&lap.session_id)?;
            Some((
                !session.car.eq_ignore_ascii_case(&selected.car),
                Reference {
                    session: session.id,
                    server_id: lap.server_session_id,
                    car: session.car.clone(),
                    kind: session.session_type.clone(),
                    lap: SyncLapTime {
                        lap_number: lap.lap_number,
                        lap_time: lap.lap_time,
                        valid: true,
                        ..Default::default()
                    },
                    caption: format!("{} · {}", session.car, session.started_at.to_seconds_text()),
                },
            ))
        })
        .collect();
    result.sort_by(|(a, r), (b, s)| {
        a.cmp(b)
            .then_with(|| r.lap.lap_time.total_cmp(&s.lap.lap_time))
    });
    result.into_iter().map(|(_, r)| r).collect()
}

#[derive(Default, Debug)]
struct Corner {
    number: i32,
    delta: Option<f32>,
    // Entry, apex, exit in km/h, fraction of the braking phase spent trail braking in percent.
    metrics: [Option<f32>; 4],
    tip_key: Option<&'static str>,
    suggestion: String,
    /// The server's corner type, shown after the number.
    kind: String,
    brake: Option<f32>,
}

fn remote_corners(json: &Value) -> Vec<Corner> {
    let Some(wrapper) = json.get("analysis") else {
        return vec![];
    };
    let data = wrapper
        .get("analysis_json")
        .filter(|v| v.is_object())
        .unwrap_or(wrapper);
    let metrics = data
        .get("driving_metrics")
        .filter(|v| v.is_object())
        .unwrap_or(data);
    let Some(rows) = metrics.get("corner_analysis").and_then(Value::as_array) else {
        return vec![];
    };
    let mut rows: Vec<_> = rows
        .iter()
        .filter_map(|row| {
            let num = |key: &str| {
                let v = row.get(key)?;
                v.as_f64()
                    .map(|n| n as f32)
                    .or_else(|| v.as_str()?.trim().parse().ok())
                    .filter(|n| n.is_finite())
            };
            let number = num("corner_number")? as i32;
            if number <= 0 {
                return None;
            }
            let apex = num("avg_apex_speed");
            let text = |key: &str| row.get(key).and_then(Value::as_str).unwrap_or("").trim();
            let suggestion = match (text("primary_issue"), text("suggestion")) {
                (_, "") => String::new(),
                ("", s) => s.into(),
                (issue, s) => format!("{issue}: {s}"),
            };
            Some(Corner {
                number,
                delta: num("time_delta"),
                metrics: [
                    num("avg_entry_speed"),
                    apex.filter(|n| *n > 0.0)
                        .or_else(|| num("avg_min_speed"))
                        .or(apex),
                    num("avg_exit_speed"),
                    num("trail_braking_pct"),
                ],
                tip_key: None,
                suggestion,
                kind: text("corner_type").into(),
                brake: num("avg_brake_point_dist")
                    .filter(|n| *n > 0.0)
                    .or_else(|| num("avg_bp")),
            })
        })
        .collect();
    rows.sort_by(|a, b| {
        b.delta
            .unwrap_or(f32::NEG_INFINITY)
            .total_cmp(&a.delta.unwrap_or(f32::NEG_INFINITY))
    });
    rows.truncate(5);
    rows
}

#[derive(Default)]
struct Local {
    refs: Vec<Reference>,
    drawn: Vec<DrawnCorner>,
    labels: Vec<(i32, f32)>,
    cards: Vec<Corner>,
    zones: Vec<super::jack_zones::Zone>,
    score: Option<ControlScore>,
}

fn displayed_number(row: &Corner, map: &[(i32, f32)]) -> i32 {
    row.brake
        .filter(|b| *b > 0.0)
        .and_then(|b| {
            map.iter()
                .filter(|(_, apex)| *apex >= b - 30.0 && *apex - b < 400.0)
                .min_by(|a, c| a.1.total_cmp(&c.1))
        })
        .map_or(row.number, |x| x.0)
}

impl Local {
    fn load(
        store: &LocalTelemetryStore,
        session: &SessionInfo,
        sessions: &[SessionInfo],
        valid: &[f32],
    ) -> Self {
        let mut data = Self {
            refs: references(
                session,
                sessions,
                store.get_all_laps_for_track(&session.track, Some(&session.track_variation)),
            ),
            ..Default::default()
        };
        let Some(mut measured) = SessionCorners::measure(store, session.id) else {
            return data;
        };
        data.score = Some(SkillLadder::score(&measured.runs, &measured.map, valid));
        measured
            .map
            .apply_official_numbers(&measured.track, &measured.variation);
        measured.map.clear_names();
        let (names, exact) =
            CornerNameCatalog::names_for(&measured.game, &measured.track, &measured.variation);
        measured.map.apply_names(&names, exact);
        data.zones = super::jack_zones::local(&measured);
        data.drawn = measured.map.drawn_corners();
        data.labels = measured
            .map
            .turns
            .iter()
            .map(|t| (t.label(), t.apex))
            .collect();
        let mut rows = measured.to_corner_analysis().corners;
        rows.sort_by(|a, b| b.time_loss.total_cmp(&a.time_loss));
        data.cards = rows
            .into_iter()
            .take(5)
            .map(|c| {
                let tip_key = if c.findings.contains(&FindingKind::ReleaseTooEarly) {
                    Some("coach.report.jack.corner_abrupt_braking")
                } else if c
                    .findings
                    .iter()
                    .any(|f| matches!(f, FindingKind::ExitSlow | FindingKind::ThrottleLate))
                {
                    Some("coach.report.jack.corner_speed_loss")
                } else {
                    None
                };
                Corner {
                    number: measured
                        .map
                        .turns
                        .iter()
                        .find(|t| t.number == c.corner_number)
                        .map_or(c.corner_number, |t| t.label()),
                    delta: (c.passes >= 2).then_some(c.time_loss),
                    metrics: [
                        Some(c.avg_entry_speed),
                        Some(c.avg_apex_speed),
                        Some(c.avg_exit_speed),
                        (c.avg_brake_distance > 0.0).then_some(c.avg_trail_braking * 100.0),
                    ],
                    tip_key,
                    ..Default::default()
                }
            })
            .collect();
        data
    }
}

#[derive(Default)]
pub(crate) struct Jack {
    lap_view: crate::lap_view::LapView,
    session: Option<i32>,
    login: Option<(i32, i32)>,
    last_ui_pass: u64,
    local: Local,
    remote: Vec<Corner>,
    remote_zones: Vec<super::jack_zones::Zone>,
    seek: Option<f64>,
    local_job: Option<mpsc::Receiver<(i32, Local)>>,
    local_ready: bool,
    remote_job: Option<mpsc::Receiver<(Vec<Corner>, Vec<super::jack_zones::Zone>)>>,
    selected_corner: Option<i32>,
}

fn job<T: Send + 'static>(
    ctx: &egui::Context,
    work: impl FnOnce() -> T + Send + 'static,
) -> mpsc::Receiver<T> {
    let ctx = ctx.clone();
    let (tx, rx) = mpsc::channel();
    thread::spawn(move || {
        let _ = tx.send(work());
        ctx.request_repaint();
    });
    rx
}

fn result<T>(job: &mut Option<mpsc::Receiver<T>>) -> Option<T> {
    let update = job.as_ref()?.try_recv();
    if matches!(update, Err(mpsc::TryRecvError::Empty)) {
        return None;
    }
    *job = None;
    update.ok()
}

/// One pass of Jack's tab: what the session list hands over for the session the track-and-car bar chose.
pub(super) struct Page<'a> {
    pub store: &'a Arc<LocalTelemetryStore>,
    pub account: &'a crate::account::Account,
    pub session: Option<&'a SessionInfo>,
    pub sessions: &'a [SessionInfo],
    pub laps: &'a [SyncLapTime],
    pub speed: Option<f32>,
    pub off_track: Option<f32>,
    /// The session's laps and analysis are in.
    pub ready: bool,
    pub error: Option<&'a str>,
    pub evidence: Option<&'a pitcrew_services::engine::jack_evidence::Card>,
    /// "You haven't driven … yet" for a track without a session of yours.
    pub no_session: String,
    pub track: Option<&'a super::selection::TrackItem>,
    pub car: Option<&'a str>,
    pub cloud: Option<i32>,
}

/// The C# corner and sector colours: a loss red, a gain teal; the sector rows grey when about even.
fn delta_colour(delta: f32, threshold: f32, grey: bool) -> egui::Color32 {
    if delta > threshold {
        RED
    } else if grey && delta >= -threshold {
        GREY
    } else {
        TEAL
    }
}

/// The C# control colours (LoadJackControlAsync): good teal, borderline gold, too much red, unknown white.
fn control_colours(value: f32, good: f32, warn: f32, warn_inclusive: bool) -> (egui::Color32, egui::Color32) {
    if !value.is_finite() {
        (egui::Color32::WHITE, argb(0x28FF_FFFF))
    } else if value < good {
        (TEAL, argb(0x554E_CDC4))
    } else if value < warn || (warn_inclusive && value <= warn) {
        (GOLD, argb(0x55FF_D93D))
    } else {
        (RED, argb(0x70E6_3946))
    }
}

impl Page<'_> {
    pub fn show(self, jack: &mut Jack, ui: &mut egui::Ui, advice: impl FnOnce(&mut egui::Ui)) {
        // JACK - DRIVING METRICS
        style::card(ui, argb(0x14E6_3946), 4, (10, 6), Some(argb(0x40E6_3946)), None, |ui| {
            style::label(ui, style::text(L::get("x.jack_driving_metrics"), 12., true, PINK));
        });
        ui.add_space(10.);
        let valid: Vec<_> = self
            .laps
            .iter()
            .filter(|l| l.valid && l.lap_time.is_finite() && l.lap_time > 0.0)
            .map(|l| l.lap_time)
            .collect();
        if let Some(session) = self.session.filter(|_| self.ready) {
            jack.load(ui, self.store, self.account, session, self.sessions, &valid);
            jack.lap_view.circuit(
                ui,
                self.store,
                &self.account.api,
                &super::selection::TrackItem::of(session),
                &session.car,
                &session.session_type,
                session.id,
                self.cloud.unwrap_or_default(),
                self.laps,
                &jack.local.refs,
                &jack.local.drawn,
                &mut jack.selected_corner,
                jack.seek.take(),
            );
        } else if let Some(track) = self.track.filter(|_| self.session.is_none()) {
            if jack.session.is_some() {
                *jack = Jack::default();
            }
            jack.lap_view.circuit(
                ui,
                self.store,
                &self.account.api,
                track,
                self.car.unwrap_or_default(),
                "",
                0,
                self.cloud.unwrap_or_default(),
                &[],
                &[],
                &[],
                &mut jack.selected_corner,
                None,
            );
            if self.cloud.is_none() {
                status(ui, &self.no_session);
            }
        } else if let Some(e) = self.error {
            ui.colored_label(egui::Color32::LIGHT_RED, e);
            ui.add_space(12.);
        } else if self.session.is_some() {
            ui.horizontal(|ui| {
                ui.spinner();
                status(ui, &L::get("ui.circuit.loading"));
            });
            ui.add_space(12.);
        } else {
            status(ui, &self.no_session);
            ui.add_space(12.);
        }
        let score = jack.local.score.filter(|_| self.ready).unwrap_or_else(|| ControlScore {
            brake_point_spread: f32::NAN,
            lap_spread: SkillLadder::lap_spread(&valid),
            min_speed_delta: f32::NAN,
            corners: 0,
        });
        control(ui, &score, self.evidence);
        let figures = [
            ("x.best_lap_2", valid.iter().copied().min_by(f32::total_cmp).map(style::lap_time), TEAL),
            (
                "x.average",
                (!valid.is_empty()).then(|| style::lap_time(valid.iter().sum::<f32>() / valid.len() as f32)),
                egui::Color32::WHITE,
            ),
            ("x.top_speed", self.speed.map(|v| format!("{v:.0} km/h")), CYAN),
            ("x.laps", (!self.laps.is_empty()).then(|| self.laps.len().to_string()), egui::Color32::WHITE),
            ("x.off_track", self.off_track.map(|v| format!("{v:.1}%")), SOFT_RED),
        ];
        ui.columns(5, |cols| {
            for (ui, (key, value, colour)) in cols.iter_mut().zip(figures) {
                style::card(ui, argb(0x12FF_FFFF), 8, (10, 7), None, Some(argb(0x1AFF_FFFF)), |ui| {
                    style::label(ui, style::text(L::get(key), 9., true, white(0x80)));
                    ui.add_space(2.);
                    style::label(ui, style::mono(value.unwrap_or_else(|| "—".into()), 15., colour));
                });
            }
        });
        ui.add_space(12.);
        if self.session.is_some() && self.ready {
            let zones = if jack.remote_zones.is_empty() { &jack.local.zones } else { &jack.remote_zones };
            super::jack_zones::show(ui, zones);
        }
        // JACK'S ADVICE
        style::card(ui, argb(0x12FF_FFFF), 8, (14, 10), Some(TEAL), None, |ui| {
            style::label(ui, style::text(L::get("x.jack_s_advice"), 10., true, TEAL));
            ui.add_space(6.);
            advice(ui);
        });
        if !(self.session.is_some() && self.ready) {
            return;
        }
        sectors(ui, self.laps);
        jack.corners(ui);
    }
}

fn status(ui: &mut egui::Ui, text: &str) {
    style::wrapped(ui, style::text(text, 9., false, white(0x60)));
}

/// CONTROL: brake point spread, lap spread and minimum speed left, why the weakest one matters, and what Jack's current
/// focus rests on.
fn control(ui: &mut egui::Ui, score: &ControlScore, evidence: Option<&pitcrew_services::engine::jack_evidence::Card>) {
    style::label(ui, style::text(L::get("x.control"), 10., true, TEAL));
    ui.add_space(6.);
    let cards = [
        (
            "x.brake_point_spread",
            "tip.brake_point_spread",
            score.brake_point_spread,
            format!("{:.1} m", score.brake_point_spread),
            control_colours(score.brake_point_spread, 3.5, 5.0, false),
        ),
        (
            "x.lap_spread",
            "tip.lap_spread",
            score.lap_spread,
            format!("{:.3}s", score.lap_spread),
            control_colours(score.lap_spread, 0.5, 1.0, true),
        ),
        (
            "x.min_speed_left",
            "tip.min_speed_left",
            score.min_speed_delta,
            format!("{:.1} km/h", score.min_speed_delta),
            control_colours(score.min_speed_delta, 1.5, 2.0, false),
        ),
    ];
    ui.columns(3, |cols| {
        for (ui, (key, tip, value, text, (fg, edge))) in cols.iter_mut().zip(cards) {
            style::card(ui, argb(0x14FF_FFFF), 8, (12, 8), Some(edge), None, |ui| {
                style::label(ui, style::text(L::get(key), 9., true, white(0x90)));
                ui.add_space(2.);
                style::label(ui, style::mono(if value.is_finite() { text } else { "—".into() }, 22., fg));
            })
            .response
            .on_hover_text(L::get(tip));
        }
    });
    ui.add_space(6.);
    if [score.brake_point_spread, score.lap_spread, score.min_speed_delta].iter().any(|v| v.is_finite()) {
        let rung = SkillLadder::weakest_rung(score);
        style::card(ui, argb(0x14FF_D93D), 8, (12, 9), Some(GOLD), None, |ui| {
            style::label(
                ui,
                style::text(L::get_args("ui.jack.why_title", &[L::get(SkillLadder::name_key(rung)).into()]), 10., true, GOLD),
            );
            ui.add_space(4.);
            style::wrapped(ui, style::text(L::get(SkillLadder::principle(rung).text_key), 11., false, white(0xE0)));
        });
        ui.add_space(8.);
    }
    evidence_card(ui, evidence);
    ui.add_space(8.);
}

/// SECTOR TIMES: best, average and the gap between them per sector of the valid laps.
fn sectors(ui: &mut egui::Ui, laps: &[SyncLapTime]) {
    let rows: Vec<_> = (0..3).filter_map(|i| Some((i + 1, sector_summary(laps, i)?))).collect();
    if rows.is_empty() {
        return;
    }
    ui.add_space(12.);
    style::card(ui, argb(0x10FF_FFFF), 8, (12, 10), None, Some(argb(0x18FF_FFFF)), |ui| {
        style::label(ui, style::text(L::get("x.sector_times"), 10., true, GOLD));
        ui.add_space(8.);
        let widths = [65., 110., 110.];
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 0.;
            ui.add_space(8.);
            for (w, key) in widths.iter().zip(["x.sector", "x.best", "x.avg"]) {
                style::cell(ui, *w, |ui| {
                    style::label(ui, style::text(L::get(key), 9., true, white(0x70)));
                });
            }
            style::label(ui, style::text(L::get("x.delta"), 9., true, white(0x70)));
        });
        for (i, (best, avg)) in rows {
            let delta = avg - best;
            let colour = delta_colour(delta, 0.01, true);
            style::card(ui, argb(0x1200_0000), 4, (8, 5), None, None, |ui| {
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 0.;
                    style::cell(ui, widths[0], |ui| {
                        style::label(ui, style::text(format!("S{i}"), 10., true, egui::Color32::WHITE));
                    });
                    style::cell(ui, widths[1], |ui| {
                        style::label(ui, style::mono(format!("{best:.3}"), 10., TEAL));
                    });
                    style::cell(ui, widths[2], |ui| {
                        style::label(ui, style::mono(format!("{avg:.3}"), 10., egui::Color32::WHITE));
                    });
                    style::cell(ui, 68., |ui| {
                        let sign = if delta > 0. { "+" } else { "" };
                        style::label(ui, style::mono(format!("{sign}{delta:.3}s"), 10., colour));
                    });
                    style::bar(ui, 120., 6., (delta.abs() * 240.).clamp(6., 120.), colour);
                });
            });
            ui.add_space(3.);
        }
    });
}

impl Jack {
    /// Starts the local measurement and the server's analysis of the session, and takes in their results.
    fn load(
        &mut self,
        ui: &egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        account: &crate::account::Account,
        session: &SessionInfo,
        sessions: &[SessionInfo],
        valid: &[f32],
    ) {
        let id = session.id;
        if self.session != Some(id) {
            let previous_job = self.local_job.take();
            *self = Self {
                session: Some(id),
                local_job: previous_job,
                ..Default::default()
            };
        }
        if let Some((loaded, data)) = result(&mut self.local_job) {
            if loaded == id {
                self.local = data;
                self.local_ready = true;
            }
        }
        if !self.local_ready && self.local_job.is_none() {
            let session = session.clone();
            let sessions = sessions.to_vec();
            let times = valid.to_vec();
            let path = store.get_database_path();
            self.local_job = Some(job(ui.ctx(), move || {
                let data = LocalTelemetryStore::open_for_reading(&path)
                    .map(|s| Local::load(&s, &session, &sessions, &times))
                    .unwrap_or_default();
                (id, data)
            }));
        }
        let api = &account.api;
        let login = super::selection::online(api).map(|u| (id, u));
        let pass = ui.ctx().cumulative_pass_nr();
        let reopened = pass.saturating_sub(self.last_ui_pass) > 1;
        self.last_ui_pass = pass;
        if self.login != login || (login.is_some() && reopened && self.remote_job.is_none()) {
            self.login = login;
            self.remote.clear();
            self.remote_zones.clear();
            self.remote_job = None;
            if login.is_some() {
                let store = Arc::clone(store);
                let api = Arc::clone(api);
                let reports = Arc::clone(&account.corner_reports);
                let synced = session.synced;
                self.remote_job = Some(job(ui.ctx(), move || {
                    store
                        .get_server_session_id(id)
                        .ok()
                        .filter(|n| *n > 0)
                        .and_then(|n| {
                            if synced {
                                reports.send(&store, &api, id, n, || false);
                            }
                            api.get_analysis(n)
                        })
                        .as_ref()
                        .map(|v| (remote_corners(v), super::jack_zones::remote(&v["analysis"])))
                        .unwrap_or_default()
                }));
            }
        }
        if let Some((corners, zones)) = result(&mut self.remote_job) {
            self.remote = corners;
            self.remote_zones = zones;
        }
    }

    /// CORNER ANALYSIS: the five corners that cost the most, each a card with the loss, the speeds through it and the
    /// trail braking. A click on a card shows the corner on the circuit.
    fn corners(&mut self, ui: &mut egui::Ui) {
        let from_server = !self.remote.is_empty();
        let rows = if from_server { &self.remote } else { &self.local.cards };
        if rows.is_empty() {
            return;
        }
        ui.add_space(12.);
        style::label(ui, style::text(L::get("x.corner_analysis"), 10., true, GOLD));
        ui.add_space(6.);
        let max_loss = rows.iter().filter_map(|c| c.delta).map(f32::abs).fold(0.15, f32::max);
        let mut clicked = None;
        for c in rows {
            let number = if from_server { displayed_number(c, &self.local.labels) } else { c.number };
            let turn = self.local.drawn.iter().find(|t| t.label == number);
            let colour = c.delta.map_or(TEAL, |d| delta_colour(d, if from_server { 0.01 } else { 0.05 }, false));
            let selected = self.selected_corner == Some(number);
            let fill = if selected { argb(0x22FF_FFFF) } else { argb(0x14FF_FFFF) };
            let card = style::card(ui, fill, 8, (12, 10), Some(colour), None, |ui| {
                ui.horizontal(|ui| {
                    let mut header = L::get_args("ui.jack.corner", &[number.into()]);
                    let extra = if from_server {
                        c.kind.clone()
                    } else {
                        turn.map(|t| t.name.clone()).unwrap_or_default()
                    };
                    if !extra.is_empty() {
                        header.push_str(&format!(" ({extra})"));
                    }
                    style::label(ui, style::text(header, 12., true, TEAL));
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if let Some(d) = c.delta {
                            egui::Frame::new()
                                .fill(argb(0x2000_0000))
                                .corner_radius(4)
                                .inner_margin(egui::Margin::symmetric(7, 2))
                                .show(ui, |ui| {
                                    let sign = if d > 0. { "+" } else { "" };
                                    style::label(ui, style::mono(format!("{sign}{d:.3}s"), 12., colour));
                                });
                            ui.add_space(8.);
                            style::bar(ui, 120., 6., (d.abs() / max_loss * 110.).clamp(8., 110.), colour);
                        }
                    });
                });
                ui.add_space(8.);
                let strip = [
                    ("x.entry", c.metrics[0], " km/h", CYAN, 260.),
                    ("x.apex", c.metrics[1], " km/h", GOLD, 260.),
                    ("x.exit", c.metrics[2], " km/h", TEAL, 260.),
                    ("x.trail_brake", c.metrics[3], "%", SOFT_RED, 100.),
                ];
                ui.columns(4, |cols| {
                    for (i, (ui, (key, value, unit, colour, full))) in cols.iter_mut().zip(strip).enumerate() {
                        style::card(ui, argb(0x1600_0000), 5, (8, 5), None, None, |ui| {
                            style::label(ui, style::text(L::get(key), 8., false, white(0x80)));
                            style::label(
                                ui,
                                style::mono(value.map_or_else(|| "—".into(), |v| format!("{v:.0}{unit}")), 11., colour),
                            );
                            ui.add_space(3.);
                            let min = if i == 3 { 4. } else { 6. };
                            let w = value.map_or(min, |v| (v / full * 90.).clamp(min, 90.));
                            style::bar(ui, ui.available_width(), 4., w, colour);
                        });
                    }
                });
                let suggestion = c.tip_key.map(L::get).unwrap_or_else(|| c.suggestion.clone());
                if !suggestion.is_empty() {
                    ui.add_space(8.);
                    style::card(ui, argb(0x14FF_D93D), 5, (8, 6), None, None, |ui| {
                        style::wrapped(ui, style::text(suggestion, 10., false, white(0xE8)));
                    });
                }
            });
            if ui
                .interact(card.response.rect, ui.id().with(("jack-corner", number)), egui::Sense::click())
                .on_hover_cursor(egui::CursorIcon::PointingHand)
                .clicked()
            {
                clicked = Some((number, turn.map(|t| f64::from(t.apex))));
            }
            ui.add_space(8.);
        }
        if let Some((number, apex)) = clicked {
            self.selected_corner = Some(number);
            self.seek = apex;
        }
    }
}

fn sector_summary(laps: &[SyncLapTime], sector: usize) -> Option<(f32, f32)> {
    let mut count = 0;
    let mut sum = 0.0f64;
    let mut best = f32::INFINITY;
    for lap in laps
        .iter()
        .filter(|l| l.valid && l.lap_time.is_finite() && l.lap_time > 0.0)
    {
        if let Some(t) =
            [lap.sector1, lap.sector2, lap.sector3][sector].filter(|t| t.is_finite() && *t > 0.0)
        {
            count += 1;
            sum += f64::from(t);
            best = best.min(t);
        }
    }
    (count > 0).then(|| (best, (sum / f64::from(count)) as f32))
}

/// What Jack's current focus rests on (C# MainWindow.JackEvidence.cs): the current drive's focus, independent of the
/// session chosen above.
pub(crate) fn evidence_card(
    ui: &mut egui::Ui,
    card: Option<&pitcrew_services::engine::jack_evidence::Card>,
) {
    style::card(ui, argb(0x144E_CDC4), 8, (12, 9), Some(TEAL), None, |ui| {
        style::label(ui, style::text(L::get("ui.jack_evidence.title"), 10., true, TEAL));
        ui.add_space(4.);
        let line = |ui: &mut egui::Ui, text: String| {
            style::wrapped(ui, style::text(text, 11., false, white(0xE0)));
        };
        let Some(card) = card else {
            line(ui, L::get("ui.jack_evidence.empty"));
            return;
        };
        let e = &card.focus;
        line(ui, L::get_args(
            "ui.jack_evidence.focus",
            &[e.label.into(), L::get(SkillLadder::name_key(e.rung)).into()],
        ));
        line(ui, if let Some(rival) = &e.rival {
            L::get_args("ui.jack_evidence.ref_rival", &[rival.as_str().into()])
        } else {
            L::get(if e.from_history {
                "ui.jack_evidence.ref_history"
            } else {
                "ui.jack_evidence.ref_own"
            })
        });
        let culture = pitcrew_services::phrases::dotnet::Culture::of(&L::lang());
        let dec = |v| {
            pitcrew_services::phrases::dotnet::f32_to_string(v, "0.00", culture)
                .expect("valid number format")
        };
        line(ui, L::get_args("ui.jack_evidence.at_stake", &[dec(e.loss).into()]));
        line(ui, L::get_args("ui.jack_evidence.based", &[e.clean.into(), e.passes.into()]));
        if e.clean < 3 {
            line(ui, L::get("ui.jack_evidence.first_impression"));
        }
        line(ui, if let Some(s) = card.median {
            L::get_args(
                "ui.jack_evidence.since",
                &[card.since.into(), dec(s).into(), dec(e.ref_seconds).into()],
            )
        } else {
            L::get("ui.jack_evidence.since_none")
        });
    });
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;
    #[test]
    fn cross_session_choices_require_matching_sim_track_and_layout_and_prefer_own_car() {
        let base = SessionInfo {
            id: 1,
            game: "AMS2".into(),
            track: "Spa".into(),
            track_variation: "GP".into(),
            car: "GT3".into(),
            ..Default::default()
        };
        let mut rows = vec![base.clone(); 6];
        for (i, row) in rows.iter_mut().enumerate() {
            row.id = i as i32 + 1;
        }
        rows[1].car = "Prototype".into();
        rows[3].track_variation = "Short".into();
        rows[4].game = "AC".into();
        rows[5].track = "Silverstone".into();
        let candidates = (1..=6)
            .map(|id| TrackLapInfo {
                session_id: id,
                lap_number: 2,
                lap_time: if id == 2 { 90.0 } else { 100.0 },
                ..Default::default()
            })
            .collect();
        let selected = references(&base, &rows, candidates);
        assert_eq!(
            selected.iter().map(|r| r.session).collect::<Vec<_>>(),
            [3, 2]
        );
    }
    #[test]
    fn server_corner_cards_sort_and_use_track_numbers_without_inventing_a_missing_measurement() {
        let entries=(1..=7).map(|n|json!({"corner_number":n,"time_delta":format!("0.{n}"),"avg_apex_speed":0,"avg_min_speed":"82.5","avg_bp":100,"avg_exit_speed":"NaN","primary_issue":"Entry","suggestion":"Hold the line"})).collect::<Vec<_>>();
        let result = remote_corners(
            &json!({"analysis":{"analysis_json":{"driving_metrics":{"corner_analysis":entries}}}}),
        );
        assert_eq!(result.len(), 5);
        assert_eq!(result[0].number, 7);
        assert_eq!(result[0].metrics, [None, Some(82.5), None, None]);
        assert_eq!(result[0].suggestion, "Entry: Hold the line");
        assert_eq!(
            displayed_number(&result[0], &[(12, 45.0), (8, 125.0), (9, 185.0)]),
            8
        );
        assert_eq!(displayed_number(&result[0], &[(9, 612.0)]), 7);
        assert!(remote_corners(&Value::Null).is_empty());
    }
    #[test]
    fn sector_rows_only_compare_positive_times_on_valid_laps() {
        let mut laps = vec![
            SyncLapTime {
                lap_time: 90.0,
                valid: true,
                sector1: Some(18.5),
                ..Default::default()
            };
            4
        ];
        laps[1].sector1 = Some(17.5);
        laps[2].valid = false;
        laps[2].sector1 = Some(1.0);
        laps[3].sector1 = Some(0.);
        assert_eq!(sector_summary(&laps, 0), Some((17.5, 18.0)));
        assert_eq!(sector_summary(&laps, 1), None);
    }
}

#[cfg(test)]
mod recording_test {
    use super::*;
    use pitcrew_services::storage::telemetry_models::TelemetryRecord;
    #[test]
    fn another_drivers_saved_lap_is_available_after_reopening_the_profile() {
        let tmp = tempfile::tempdir().unwrap();
        let db = LocalTelemetryStore::new();
        assert!(db.initialize(tmp.path().to_str()));
        let mut ids = Vec::new();
        for (car, variant, game) in [
            ("A", "GP", "AMS2"),
            ("B", "GP", "AMS2"),
            ("C", "Short", "AMS2"),
            ("D", "GP", "AC"),
        ] {
            let id = db
                .start_session(
                    "Reference circuit",
                    car,
                    "Practice",
                    Some(variant),
                    None,
                    1000.,
                    Some(game),
                    None,
                    None,
                    None,
                    None,
                )
                .unwrap();
            for i in 1..=24 {
                let t = i as f32 * std::f32::consts::TAU / 24.;
                db.save_telemetry(&TelemetryRecord {
                    lap: 0,
                    lap_distance: i as f32 * 40.,
                    lap_time: i as f32 * 2.,
                    speed: 20.,
                    world_position: Some(vec![100. * t.cos(), 0., 100. * t.sin()]),
                    ..Default::default()
                })
                .unwrap();
            }
            db.save_lap_time(1, 48., Some(16.), Some(16.), Some(16.), true)
                .unwrap();
            db.end_session().unwrap();
            ids.push(id);
        }
        let reader = LocalTelemetryStore::open_for_reading(&db.get_database_path()).unwrap();
        let list = db.get_all_sessions().unwrap();
        let selected = list.iter().find(|r| r.id == ids[0]).unwrap();
        let data = Local::load(&reader, selected, &list, &[48.]);
        assert_eq!(data.refs.len(), 1);
        let reference = &data.refs[0];
        assert_eq!(reference.session, ids[1]);
        assert!(reference.caption.starts_with("B · "));
        assert_eq!(
            reader
                .get_lap_positions_local(reference.session, reference.lap.lap_number, Some(48.))
                .len(),
            24
        );
    }
}
