//! Jack's lap comparison (C# DashJackCircuitPanel and DashJackChartBorder). The circuit and the stacked
//! telemetry chart share one distance cursor.
use std::{
    sync::{mpsc, Arc},
    thread,
    time::Duration,
};

#[path = "sessions/comparison.rs"]
mod comparison;

use crate::sessions::{
    jack::Reference,
    selection::{online, TrackItem},
    style,
};
use eframe::egui::{self, Color32, Pos2, Sense, Shape, Stroke};
use pitcrew_core::{
    coaching::{track_corner_map::DrawnCorner, LapPath},
    timing::format_lap_time,
};
use pitcrew_services::{
    api::PitCrewApiClient,
    phrases::L,
    storage::{
        telemetry_models::{LocalLapPositionPoint, SyncLapTime},
        LocalTelemetryStore,
    },
};

/// Lap 1 cyan, lap 2 gold, as on the C# circuit and its lap pickers.
const COLOURS: [Color32; 2] = [
    Color32::from_rgb(0x00, 0xE5, 0xFF),
    Color32::from_rgb(0xFF, 0xD9, 0x3D),
];

#[derive(Clone, Copy, PartialEq, Eq)]
struct LapKey {
    session: i32,
    lap: i32,
    seconds_bits: u32,
    remote: bool,
}
impl LapKey {
    fn new(session: i32, lap: &SyncLapTime) -> Self {
        Self {
            session,
            lap: lap.lap_number,
            seconds_bits: lap.lap_time.to_bits(),
            remote: false,
        }
    }
    fn seconds(self) -> f64 {
        f64::from(f32::from_bits(self.seconds_bits))
    }
    fn label(self) -> String {
        format!(
            "{} · {}",
            L::get_args("ui.hud.lap_n", &[self.lap.into()]),
            format_lap_time(self.seconds())
        )
    }
}

#[derive(Clone, Copy, Default)]
struct Sample {
    d: f64,
    x: f64,
    z: f64,
    speed: f64,
    brake: f64,
    throttle: f64,
    steer: f64,
    gear: i32,
    clutch: f64,
    tyres: Option<[[f64; 3]; 4]>,
    brakes: Option<[f64; 4]>,
    time: f64,
}

#[derive(Default, Clone)]
struct Lap {
    points: Vec<Sample>,
}
impl Lap {
    fn from_positions(mut raw: Vec<LocalLapPositionPoint>, official: f64) -> Self {
        raw.retain(|p| p.dist.is_finite() && p.x.is_finite() && p.z.is_finite());
        let raw = LapPath::clean(
            raw,
            |p| p.dist,
            |p| (p.x, p.z),
            |p, d| LocalLapPositionPoint {
                dist: d,
                ..p.clone()
            },
        );
        let mut points: Vec<Sample> = Vec::with_capacity(raw.len());
        for p in raw {
            if points.last().is_some_and(|last| p.dist <= last.d) {
                continue;
            }
            let speed = if p.speed.is_finite() {
                p.speed.max(0.0)
            } else {
                0.0
            };
            // Position rows do not contain their lap clock. Integrate the measured
            // speed through each section, then align a full trace to its official time.
            let elapsed = points.last().map_or(0.0, |prev| {
                prev.time + (p.dist - prev.d) / ((prev.speed / 3.6 + speed) * 0.5).max(1.0)
            });
            points.push(Sample {
                d: p.dist,
                steer: p.steering.clamp(-1.0, 1.0) * 100.0,
                gear: p.gear,
                clutch: p.clutch.clamp(0.0, 1.0) * 100.,
                tyres: p.tyre_temps,
                brakes: p.brake_temps,
                x: p.x,
                z: p.z,
                speed: speed * 3.6,
                throttle: p.throttle.clamp(0.0, 1.0) * 100.0,
                brake: p.brake.clamp(0.0, 1.0) * 100.0,
                time: elapsed,
            });
        }
        if let (Some(first), Some(last)) = (points.first(), points.last()) {
            if last.time > 0.0 && official.is_finite() && official > 0.0 && first.d < last.d * 0.05
            {
                let scale = official / last.time;
                for p in &mut points {
                    p.time *= scale;
                }
            }
        }
        Self { points }
    }
    fn at(&self, distance: f64) -> Option<Sample> {
        let i = self.points.partition_point(|p| p.d < distance);
        let b = *self.points.get(i)?;
        if b.d == distance {
            return Some(b);
        }
        let a = *self.points.get(i.checked_sub(1)?)?;
        let fraction = (distance - a.d) / (b.d - a.d);
        let mix = |a: f64, b: f64| a + (b - a) * fraction;
        Some(Sample {
            d: distance,
            steer: mix(a.steer, b.steer),
            gear: a.gear,
            clutch: mix(a.clutch, b.clutch),
            tyres: a.tyres,
            brakes: a.brakes,
            x: mix(a.x, b.x),
            z: mix(a.z, b.z),
            speed: mix(a.speed, b.speed),
            brake: mix(a.brake, b.brake),
            throttle: mix(a.throttle, b.throttle),
            time: mix(a.time, b.time),
        })
    }
    fn distance_at_time(&self, time: f64) -> Option<f64> {
        let i = self.points.partition_point(|p| p.time < time);
        let b = self.points.get(i).or_else(|| self.points.last())?;
        if i == 0 || i >= self.points.len() {
            return Some(b.d);
        }
        let a = self.points[i - 1];
        Some(a.d + (b.d - a.d) * ((time - a.time) / (b.time - a.time)).clamp(0.0, 1.0))
    }
}

type Selection = [Option<LapKey>; 2];
struct Loaded {
    selection: Selection,
    traces: [Lap; 2],
    incompatible: bool,
}
impl Loaded {
    fn new(selection: Selection, mut traces: [Lap; 2]) -> Self {
        let incompatible =
            traces.iter().all(|l| l.points.len() >= 10) && !same_layout(&traces[0], &traces[1]);
        if incompatible {
            traces[1] = Lap::default();
        }
        Self {
            selection,
            traces,
            incompatible,
        }
    }
}
// Two versions of a mod can have identical stored track, layout and game labels.
// Use the original client's intersection-over-union guard before overlaying the geometry.
fn same_layout(left: &Lap, right: &Lap) -> bool {
    fn bounds(lap: &Lap) -> [f64; 4] {
        lap.points.iter().fold(
            [
                f64::INFINITY,
                f64::INFINITY,
                f64::NEG_INFINITY,
                f64::NEG_INFINITY,
            ],
            |[x0, z0, x1, z1], p| [x0.min(p.x), z0.min(p.z), x1.max(p.x), z1.max(p.z)],
        )
    }
    let a = bounds(left);
    let b = bounds(right);
    let intersection =
        (a[2].min(b[2]) - a[0].max(b[0])).max(0.) * (a[3].min(b[3]) - a[1].max(b[1])).max(0.);
    let union = (a[2] - a[0]) * (a[3] - a[1]) + (b[2] - b[0]) * (b[3] - b[1]) - intersection;
    union > 0. && intersection / union >= 0.6
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Follow {
    Preview, // Before playback, zoom around the mouse.
    Replay,
    Manual,  // A pan suspends following until the next Play or zoom.
}

struct MapCamera {
    zoom: f32,
    pan: egui::Vec2,
    follow: Follow,
}

impl Default for MapCamera {
    fn default() -> Self {
        Self { zoom: 1., pan: egui::Vec2::ZERO, follow: Follow::Preview }
    }
}

#[derive(Default)]
pub struct LapView {
    catalogue: comparison::Catalogue,
    server_id: i32,
    session: Option<i32>,
    chosen: Selection,
    loaded: Selection,
    traces: [Lap; 2],
    pending: Option<mpsc::Receiver<Loaded>>,
    cursor: f64,
    playing: bool,
    requested_distance: Option<f64>,
    camera: MapCamera,
    chart_range: Option<(f64, f64)>,
    incompatible: bool,
    /// The playback speed, an index into SPEEDS; none is 1x.
    speed: Option<usize>,
    drag_from: Option<f64>,
}

fn sampled(points: &[Sample], width: f32) -> impl Iterator<Item = &Sample> {
    let count = (width.max(100.0) * 2.0) as usize;
    let stride = points.len().div_ceil(count).max(1);
    points.iter().step_by(stride).chain(points.last())
}

fn best_lap(laps: &[SyncLapTime]) -> Option<&SyncLapTime> {
    laps.iter()
        .filter(|l| l.valid && l.lap_time.is_finite() && l.lap_time > 0.)
        .min_by(|a, b| a.lap_time.total_cmp(&b.lap_time))
}

impl LapView {
    pub(crate) fn circuit(
        &mut self,
        ui: &mut egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        api: &Arc<PitCrewApiClient>,
        track: &TrackItem,
        car: &str,
        kind: &str,
        session: i32,
        server_id: i32,
        laps: &[SyncLapTime],
        refs: &[Reference],
        corners: &[DrawnCorner],
        selected: &mut Option<i32>,
        seek: Option<f64>,
    ) {
        let cloud = (laps.is_empty() && server_id > 0).then_some(server_id);
        let scope = comparison::Scope {
            track: track.clone(),
            car: car.to_owned(),
            kind: kind.to_owned(),
            owner: online(api),
            session,
            cloud,
        };
        if self.catalogue.scope.as_ref() != Some(&scope) {
            *self = Self {
                catalogue: comparison::Catalogue::start(ui.ctx(), api, scope),
                ..Self::default()
            };
            *selected = None;
        }
        self.catalogue.poll();
        self.server_id = server_id;
        self.dashboard(ui, store, session, laps, refs, corners, selected, seek);
    }

    fn load(&mut self, store: &Arc<LocalTelemetryStore>, ctx: &egui::Context) {
        if let Some(rx) = &self.pending {
            match rx.try_recv() {
                Ok(Loaded {
                    selection: keys,
                    traces: laps,
                    incompatible,
                }) => {
                    self.pending = None;
                    if keys == self.chosen {
                        self.traces = laps;
                        self.incompatible = incompatible;
                        self.chart_range = None;
                        self.loaded = keys;
                        self.cursor = self.traces[0].points.first().map_or(0.0, |p| p.d);
                    }
                }
                Err(mpsc::TryRecvError::Disconnected) => {
                    self.pending = None;
                    self.traces = Default::default();
                    self.incompatible = false;
                    self.loaded = self.chosen;
                }
                Err(mpsc::TryRecvError::Empty) => (),
            }
        }
        if self.pending.is_some() || self.loaded == self.chosen {
            return;
        }
        let keys = self.chosen;
        let (tx, rx) = mpsc::channel();
        self.pending = Some(rx);
        let store = store.clone();
        let ctx = ctx.clone();
        let pinned = keys.map(|k| k.and_then(|key| self.catalogue.pinned(key)));
        let access = self.catalogue.access.clone();
        let cached: [Option<Lap>; 2] =
            std::array::from_fn(|i| (keys[i] == self.loaded[i] && !self.traces[i].points.is_empty()).then(|| self.traces[i].clone()));
        thread::spawn(move || {
            let mut cached = cached;
            let laps = std::array::from_fn(|i| {
                if let Some(lap) = cached[i].take() {
                    return lap;
                }
                if let Some(lap) = &pinned[i] {
                    return lap.as_ref().clone();
                }
                keys[i].map_or_else(Lap::default, |k| k.load(&store, access.as_ref()))
            });
            let _ = tx.send(Loaded::new(keys, laps));
            ctx.request_repaint();
        });
    }

    #[cfg(test)]
    pub fn ui(
        &mut self,
        ui: &mut egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        session: i32,
        laps: &[SyncLapTime],
    ) {
        self.dashboard(ui, store, session, laps, &[], &[], &mut None, None);
    }

    /// Jack's CIRCUIT OVERVIEW card (lap pickers, the lap readouts either side of the circuit, the playback row) and the
    /// TELEMETRY COMPARISON card under it, as the C# DashJackCircuitPanel and DashJackChartBorder.
    pub(crate) fn dashboard(
        &mut self,
        ui: &mut egui::Ui,
        store: &Arc<LocalTelemetryStore>,
        session: i32,
        laps: &[SyncLapTime],
        references: &[Reference],
        corners: &[DrawnCorner],
        selected: &mut Option<i32>,
        seek: Option<f64>,
    ) {
        if let Some(distance) = seek {
            self.requested_distance = Some(distance);
        }
        if self.session != Some(session) || self.chosen[0].is_none() && !laps.is_empty() {
            self.session = Some(session);
            self.camera = MapCamera::default();
            let best = best_lap(laps).or_else(|| laps.first());
            self.chosen = [best.map(|l| LapKey::new(session, l)), None];
            self.playing = false;
        }
        if self.chosen[0].is_none() {
            self.chosen[0] = self.catalogue.best();
        }
        let mut chart = None;
        let mut shared_corners = Vec::new();
        card(ui, style::argb(0x10FF_FFFF), 8, 8, |ui| {
            style::label(ui, style::text(L::get("x.circuit_overview"), 10., true, style::TEAL));
            ui.add_space(6.);
            self.pickers(ui, session, laps, references);
            ui.add_space(4.);
            self.load(store, ui.ctx());
            if self.loaded != self.chosen {
                ui.horizontal(|ui| {
                    ui.spinner();
                    status(ui, &L::get("ui.circuit.loading"));
                });
                return;
            }
            let first = &self.traces[0];
            let (Some(start), Some(end)) = (first.points.first(), first.points.last()) else {
                self.catalogue.preview(ui, store);
                return;
            };
            let (start, end) = (start.d, end.d);
            if end <= start || first.points.len() < 10 {
                status(ui, &L::get("ui.circuit.insufficient_position_data"));
                return;
            }
            if let Some(d) = self.requested_distance.take() {
                self.cursor = d.clamp(start, end);
                self.playing = false;
            }
            let corners = if corners.is_empty() {
                shared_corners = self.catalogue.corners(first);
                shared_corners.as_slice()
            } else {
                corners
            };
            self.advance(ui, start);
            let side = 180.;
            let height = 336.;
            ui.horizontal_top(|ui| {
                ui.spacing_mut().item_spacing.x = 6.;
                let centre = (ui.available_width() - 2. * (side + 6.)).max(160.);
                ui.allocate_ui_with_layout(egui::vec2(side, height), egui::Layout::top_down(egui::Align::Min), |ui| {
                    ui.set_width(side);
                    readout(ui, &self.traces, 0, self.cursor);
                });
                ui.allocate_ui_with_layout(egui::vec2(centre, height), egui::Layout::top_down(egui::Align::Min), |ui| {
                    ui.set_width(centre);
                    self.map(ui, corners, selected);
                    ui.add_space(6.);
                    self.playback(ui, start, end);
                });
                ui.allocate_ui_with_layout(egui::vec2(side, height), egui::Layout::top_down(egui::Align::Min), |ui| {
                    ui.set_width(side);
                    readout(ui, &self.traces, 1, self.cursor);
                });
            });
            ui.add_space(4.);
            let text = if self.incompatible {
                L::get("ui.circuit.lap2_other_layout")
            } else if self.chosen[1].is_some() && self.traces[1].points.len() < 10 {
                L::get("ui.circuit.insufficient_position_data")
            } else if corners.is_empty() {
                L::get("ui.circuit.zoom_status")
            } else {
                L::get_args("ui.circuit.corners_status", &[corners.len().into()])
            };
            ui.vertical_centered(|ui| status(ui, &text));
            chart = Some((start, end));
        });
        ui.add_space(12.);
        if let Some((start, end)) = chart {
            let corners = if corners.is_empty() { &shared_corners } else { corners };
            egui::Frame::new()
                .fill(style::argb(0xFF0A_0A18))
                .corner_radius(8)
                .show(ui, |ui| {
                    ui.set_min_width(ui.available_width());
                    self.legend(ui);
                    self.chart(ui, start, end, corners, selected);
                });
            ui.add_space(12.);
        }
    }

    fn pickers(&mut self, ui: &mut egui::Ui, session: i32, laps: &[SyncLapTime], references: &[Reference]) {
        let previous = self.chosen;
        // A pinned server lap can also be present as its synced local copy.
        let server_id = self.server_id;
        let same_lap = |a: Option<LapKey>, b: Option<LapKey>| {
            let (Some(a), Some(b)) = (a, b) else {
                return false;
            };
            if a.lap != b.lap {
                return false;
            }
            if a.remote == b.remote {
                return a.session == b.session;
            }
            let (local, remote) = if a.remote { (b, a) } else { (a, b) };
            let id = if local.session == session {
                server_id
            } else {
                references.iter().find(|r| r.session == local.session).map_or(0, |r| r.server_id)
            };
            id > 0 && remote.session == id
        };
        ui.columns(2, |cols| {
            for (slot, ui) in cols.iter_mut().enumerate() {
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 4.;
                    let (dot, _) = ui.allocate_exact_size(egui::vec2(8., 8.), Sense::hover());
                    ui.painter().circle_filled(dot.center(), 4., COLOURS[slot]);
                    style::label(ui, style::text(L::get(if slot == 0 { "x.lap_1" } else { "x.lap_2" }), 9., false, COLOURS[slot]));
                    let none = L::get("ui.circuit.none_option");
                    let caption = |key: LapKey| self.catalogue.caption(key, references);
                    let mono = |t: String| egui::RichText::new(t).font(egui::FontId::monospace(9.)).color(Color32::WHITE);
                    egui::ComboBox::from_id_salt(("jack_lap", slot))
                        .width(ui.available_width().clamp(120., 420.))
                        .selected_text(mono(self.chosen[slot].map_or_else(|| none.clone(), caption)))
                        .show_ui(ui, |ui| {
                            if slot == 1 {
                                ui.selectable_value(&mut self.chosen[slot], None, mono(none.clone()));
                            } else if let Some(best) = best_lap(laps) {
                                ui.selectable_value(
                                    &mut self.chosen[slot],
                                    Some(LapKey::new(session, best)),
                                    mono(L::get("ui.circuit.best_lap_option")),
                                );
                            }
                            let choices = self.catalogue.choices(session, self.server_id, laps, references, &self.traces[0]);
                            let columns = comparison::Columns::new(&choices);
                            let mut header = false;
                            for choice in choices {
                                if slot == 1 && same_lap(Some(choice.key), self.chosen[0]) {
                                    continue;
                                }
                                let label = if choice.pinned {
                                    mono(choice.label.clone()).color(style::GOLD)
                                } else {
                                    if !header {
                                        ui.separator();
                                        ui.label(mono(columns.header()).color(style::white(0xa0)));
                                        header = true;
                                    }
                                    mono(columns.row(&choice))
                                };
                                ui.selectable_value(&mut self.chosen[slot], Some(choice.key), label)
                                    .on_hover_text(choice.label);
                            }
                        });
                });
            }
        });
        if same_lap(self.chosen[0], self.chosen[1]) {
            self.chosen[1] = None;
        }
        if previous != self.chosen {
            self.playing = false;
        }
        if previous[0] != self.chosen[0] {
            self.camera = MapCamera::default();
        }
    }

    fn toggle_playback(&mut self, start: f64, end: f64) {
        self.playing = !self.playing;
        if self.playing {
            if self.cursor >= end {
                self.cursor = start;
            }
            self.camera.follow = Follow::Replay;
        }
    }

    /// Moves the cursor along the lap while it plays, at the chosen speed.
    fn advance(&mut self, ui: &egui::Ui, start: f64) {
        if !self.playing {
            return;
        }
        let first = &self.traces[0];
        let duration = first.points.last().map_or(0.0, |p| p.time);
        let elapsed = first.at(self.cursor).map_or(0.0, |p| p.time)
            + ui.input(|s| f64::from(s.stable_dt.min(0.15))) * SPEEDS[self.speed.unwrap_or(NORMAL_SPEED).min(SPEEDS.len() - 1)];
        self.cursor = first.distance_at_time(elapsed).unwrap_or(start);
        self.playing = elapsed < duration;
        ui.ctx().request_repaint_after(Duration::from_millis(16));
    }

    /// ▶, the timeline, "M:SS / M:SS", the playback speed and ⟲.
    fn playback(&mut self, ui: &mut egui::Ui, start: f64, end: f64) {
        let first = &self.traces[0];
        let duration = first.points.last().map_or(0.0, |p| p.time);
        let elapsed = first.at(self.cursor).map_or(0.0, |p| p.time);
        ui.horizontal(|ui| {
            let small = |t: &str, c: Color32, size: f32| egui::Button::new(egui::RichText::new(t).size(size).color(c)).fill(style::white(0x20));
            if ui
                .add_sized([28., 22.], small(if self.playing { "⏸" } else { "▶" }, style::TEAL, 10.))
                .on_hover_text(L::get("x.play_pause"))
                .clicked()
            {
                self.toggle_playback(start, end);
                ui.ctx().request_repaint();
            }
            let label_width = 70.;
            let combo_width = 55.;
            let rest = (ui.available_width() - label_width - combo_width - 22. - 6. * ui.spacing().item_spacing.x - 20.).max(40.);
            ui.spacing_mut().slider_width = rest;
            if ui
                .add(egui::Slider::new(&mut self.cursor, start..=end).show_value(false))
                .changed()
            {
                self.playing = false;
            }
            ui.add_sized(
                [label_width, 22.],
                egui::Label::new(style::text(
                    format!("{} / {}", clock(elapsed), clock(duration)),
                    9.,
                    false,
                    style::white(0x80),
                )),
            );
            egui::ComboBox::from_id_salt("jack-playback-speed")
                .width(combo_width)
                .selected_text(egui::RichText::new(speed_text(self.speed.unwrap_or(NORMAL_SPEED))).size(9.))
                .show_ui(ui, |ui| {
                    for i in 0..SPEEDS.len() {
                        if ui.selectable_label(self.speed.unwrap_or(NORMAL_SPEED) == i, speed_text(i)).clicked() {
                            self.speed = Some(i);
                        }
                    }
                });
            if ui
                .add_sized([22., 22.], small("⟲", style::white(0x80), 12.))
                .on_hover_text(L::get("x.reset_zoom_and_position"))
                .clicked()
            {
                self.camera = MapCamera::default();
                self.chart_range = None;
                self.cursor = start;
                self.playing = false;
                ui.ctx().request_repaint();
            }
        });
    }

    /// The chart's header: its title, the colours of both laps' channels, and how to zoom.
    fn legend(&self, ui: &mut egui::Ui) {
        egui::Frame::new().inner_margin(egui::Margin { left: 8, right: 8, top: 6, bottom: 2 }).show(ui, |ui| {
            ui.horizontal(|ui| {
                style::label(ui, style::text(L::get("x.telemetry_comparison"), 9., true, style::white(0x80)));
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    style::label(ui, style::text(L::get("x.scroll_zoom_drag_select_right_click_rese"), 7., false, style::white(0x50)));
                    ui.with_layout(egui::Layout::top_down(egui::Align::Center), |ui| {
                        let channels = ["x.speed", "x.throttle", "x.brake", "x.steering", "x.gear"];
                        let laps = if self.traces[1].points.len() >= 10 { 2 } else { 1 };
                        for slot in 0..laps {
                            ui.horizontal(|ui| {
                                ui.spacing_mut().item_spacing.x = 2.;
                                let name = self.chosen[slot].map_or_else(
                                    || L::get(if slot == 0 { "x.best_lap" } else { "x.lap_2_2" }),
                                    LapKey::label,
                                );
                                style::label(ui, style::text(name, 8., true, COLOURS[slot]));
                                ui.add_space(6.);
                                for (row, key) in channels.iter().enumerate() {
                                    let (r, _) = ui.allocate_exact_size(egui::vec2(14., 3.), Sense::hover());
                                    ui.painter().rect_filled(r, 1., ROWS[row].colours[slot]);
                                    style::label(ui, style::text(L::get(key), 7., false, style::white(0x70)));
                                    ui.add_space(4.);
                                }
                            });
                        }
                    });
                });
            });
        });
    }

    fn set_cursor(&mut self, distance: f64) {
        if let (Some(first), Some(last)) =
            (self.traces[0].points.first(), self.traces[0].points.last())
        {
            self.cursor = distance.clamp(first.d, last.d);
            self.playing = false;
        }
    }

    fn map(&mut self, ui: &mut egui::Ui, corners: &[DrawnCorner], selected: &mut Option<i32>) {
        let bounds = self.traces.iter().flat_map(|l| &l.points).fold(
            [
                f64::INFINITY,
                f64::NEG_INFINITY,
                f64::INFINITY,
                f64::NEG_INFINITY,
            ],
            |[x0, x1, z0, z1], p| [x0.min(p.x), x1.max(p.x), z0.min(p.z), z1.max(p.z)],
        );
        let [x0, x1, z0, z1] = bounds;
        if x1 - x0 < 0.01 && z1 - z0 < 0.01 {
            status(ui, &L::get("ui.circuit.insufficient_position_data"));
            return;
        }
        let (r, response) = ui.allocate_exact_size(
            egui::vec2(ui.available_width(), 300.),
            Sense::click_and_drag(),
        );
        let response = response.on_hover_cursor(egui::CursorIcon::PointingHand);
        let rect = r.shrink(8.0);
        let panning = response.dragged_by(egui::PointerButton::Secondary)
            || response.dragged_by(egui::PointerButton::Middle);
        let camera = &mut self.camera;
        if panning {
            if camera.follow == Follow::Replay {
                camera.follow = Follow::Manual;
            }
            camera.pan += response.drag_delta();
        }
        if response.hovered() {
            let scroll = ui.input(|s| s.raw_scroll_delta.y);
            if scroll != 0.0 {
                let previous = camera.zoom;
                camera.zoom = (previous * 1.15_f32.powf(scroll.signum())).clamp(1., 20.);
                if camera.follow == Follow::Manual {
                    camera.follow = Follow::Replay;
                }
                if let Some(mouse) = response.hover_pos() {
                    let before = mouse - rect.center();
                    camera.pan = before - (before - camera.pan) * (camera.zoom / previous);
                }
                ui.input_mut(|i| i.smooth_scroll_delta.y = 0.);
            }
        }
        let scale = f64::from(camera.zoom)
            * (f64::from(rect.width()) / (x1 - x0).max(0.01))
                .min(f64::from(rect.height()) / (z1 - z0).max(0.01));
        let offset = |p: &Sample| egui::vec2(
            ((p.x - (x0 + x1) * 0.5) * scale) as f32,
            (((z0 + z1) * 0.5 - p.z) * scale) as f32,
        );
        let following = camera.zoom > 1. && camera.follow == Follow::Replay;
        if camera.zoom <= 1. {
            camera.pan = egui::Vec2::ZERO;
        } else if following {
            // Use the exact same interpolated position and projection as the cyan marker.
            if let Some(point) = self.traces[0].at(self.cursor) {
                camera.pan = -offset(&point);
            }
        } else {
            // WPF ClampPan uses half the circuit span, so starting a pan at a track
            // extremity doesn't make the camera jump back towards the middle.
            let limit = ((x1 - x0).max(z1 - z0) * scale * 0.5) as f32;
            camera.pan = camera.pan.clamp(egui::Vec2::splat(-limit), egui::Vec2::splat(limit));
        }
        let origin = rect.center() + camera.pan;
        let to_screen = |p: &Sample| origin + offset(p);
        // Panning must never seek or pause playback. Hovering over a paused,
        // centred car must not make the track move underneath the pointer.
        if !panning && (response.clicked_by(egui::PointerButton::Primary)
            || response.dragged_by(egui::PointerButton::Primary)
            || (response.hovered() && !self.playing && !following))
        {
            if let Some(pos) = response.hover_pos() {
                let nearest = self.traces[0].points.iter().min_by(|a, b| {
                    to_screen(a)
                        .distance_sq(pos)
                        .total_cmp(&to_screen(b).distance_sq(pos))
                });
                if let Some(p) = nearest.filter(|p| to_screen(p).distance(pos) < 18.0) {
                    let distance = p.d;
                    if response.clicked_by(egui::PointerButton::Primary) {
                        *selected = corner_at(corners, distance);
                    }
                    self.set_cursor(distance);
                }
            }
        }
        let painter = ui.painter_at(r);
        painter.rect_filled(r, 4.0, style::argb(0xFF08_0814));
        for slot in [1, 0] {
            let trace = &self.traces[slot];
            if trace.points.len() < 2 {
                continue;
            }
            let path = sampled(&trace.points, r.width()).map(to_screen).collect();
            // The broad reference line remains visible even on the driver's exact line.
            painter.add(Shape::line(
                path,
                Stroke::new(if slot == 0 { 1.8_f32 } else { 3.8_f32 }, COLOURS[slot]),
            ));
            if let Some(p) = trace.at(self.cursor) {
                painter.circle_filled(
                    to_screen(&p),
                    if slot == 0 { 3.0 } else { 5.0 },
                    COLOURS[slot],
                );
            }
        }
        let trace = &self.traces[0];
        for corner in corners {
            let Some(point) = trace.at(corner.apex.into()) else {
                continue;
            };
            let colour = if *selected == Some(corner.label) {
                style::GOLD
            } else {
                style::white(0xD0)
            };
            let start = trace
                .points
                .partition_point(|p| p.d < f64::from(corner.start));
            let end = trace
                .points
                .partition_point(|p| p.d <= f64::from(corner.end));
            let draw_segment = |segment: &[Sample]| {
                if segment.len() > 1 {
                    painter.add(Shape::line(
                        sampled(segment, r.width()).map(to_screen).collect(),
                        Stroke::new(2.5_f32, colour.gamma_multiply(0.68)),
                    ));
                }
            };
            if corner.start > corner.end {
                draw_segment(&trace.points[start..]);
                draw_segment(&trace.points[..end]);
            } else {
                draw_segment(&trace.points[start..end]);
            }
            let point = to_screen(&point);
            painter.circle_filled(point, 2.4, colour);
            let name = format!("T{} {}", corner.label, corner.name);
            let horizontal = if point.x > rect.center().x {
                egui::Align::Max
            } else {
                egui::Align::Min
            };
            let vertical = if point.y < r.top() + 16. {
                egui::Align::Min
            } else {
                egui::Align::Max
            };
            let align = egui::Align2([horizontal, vertical]);
            painter.text(point, align, name, egui::FontId::proportional(11.0), colour);
        }
    }

    /// The MoTeC-style stacked chart (C# TelemetryChartRenderer): speed, throttle, brake, steering and gear in rows of 80
    /// px over one distance axis, lap 2 behind lap 1, the corners as faint lines, the playback cursor white. Scroll zooms,
    /// a drag selects a stretch, a right click shows the whole lap again.
    fn chart(&mut self, ui: &mut egui::Ui, start: f64, end: f64, corners: &[DrawnCorner], selected: &mut Option<i32>) {
        const ROW: f32 = 80.;
        const GAP: f32 = 2.;
        const AXIS: f32 = 22.;
        const TOP: f32 = 4.;
        const Y_AXIS: f32 = 42.;
        let rows_h = ROWS.len() as f32 * ROW + (ROWS.len() - 1) as f32 * GAP;
        let (r, response) = ui.allocate_exact_size(egui::vec2(ui.available_width(), rows_h + AXIS + TOP), Sense::click_and_drag());
        let response = response.on_hover_cursor(egui::CursorIcon::Crosshair);
        let plot = egui::Rect::from_min_max(egui::pos2(r.left() + Y_AXIS, r.top() + TOP), egui::pos2(r.right() - 6., r.top() + TOP + rows_h));
        if plot.width() < 10. || end <= start {
            return;
        }
        if response.clicked_by(egui::PointerButton::Secondary) {
            self.chart_range = None;
        }
        let (mut from, mut to) = self.chart_range.unwrap_or((start, end));
        let full = end - start;
        let to_d = |x: f32, from: f64, to: f64| from + f64::from(((x - plot.left()) / plot.width()).clamp(0., 1.)) * (to - from);
        if response.hovered() {
            let scroll = ui.input(|s| s.raw_scroll_delta.y);
            if scroll != 0.0 {
                let ratio = response.hover_pos().map_or(0.5, |p| f64::from(((p.x - plot.left()) / plot.width()).clamp(0., 1.)));
                let center = from + ratio * (to - from);
                let span = ((to - from) * if scroll > 0. { 0.8 } else { 1.25 }).clamp((full / 100.).max(10.).min(full), full);
                from = (center - span * 0.5).clamp(start, end - span);
                to = from + span;
                self.chart_range = Some((from, to));
                ui.input_mut(|i| i.smooth_scroll_delta.y = 0.);
            }
        }
        // A drag with the left button selects the stretch to zoom into.
        if response.drag_started_by(egui::PointerButton::Primary) {
            self.drag_from = response.interact_pointer_pos().map(|p| to_d(p.x, from, to));
        }
        let drag_to = response.interact_pointer_pos().map(|p| to_d(p.x, from, to));
        if response.drag_stopped() {
            if let (Some(a), Some(b)) = (self.drag_from.take(), drag_to) {
                let (a, b) = (a.min(b), a.max(b));
                if b - a > (full / 200.).max(5.) {
                    self.chart_range = Some((a, b));
                    (from, to) = (a, b);
                }
            }
        }
        if response.clicked_by(egui::PointerButton::Primary) || (response.hovered() && !self.playing && !response.dragged()) {
            if let Some(pos) = response.hover_pos().filter(|p| plot.x_range().contains(p.x)) {
                let d = to_d(pos.x, from, to);
                if response.clicked_by(egui::PointerButton::Primary) {
                    *selected = corner_at(corners, d);
                }
                self.set_cursor(d);
            }
        }
        let painter = ui.painter_at(r);
        painter.rect_filled(r, egui::CornerRadius { nw: 0, ne: 0, sw: 8, se: 8 }, style::argb(0xFF0A_0A18));
        let x = |d: f64| plot.left() + ((d - from) / (to - from)) as f32 * plot.width();
        let small = egui::FontId::proportional(8.);
        for (i, row) in ROWS.iter().enumerate() {
            let top = plot.top() + i as f32 * (ROW + GAP);
            let lane = egui::Rect::from_min_size(egui::pos2(plot.left(), top), egui::vec2(plot.width(), ROW));
            if i % 2 == 1 {
                painter.rect_filled(egui::Rect::from_min_size(egui::pos2(r.left(), top), egui::vec2(r.width(), ROW)), 0., style::argb(0x06FF_FFFF));
            }
            let value = |p: &Sample| match i {
                0 => p.speed,
                1 => p.throttle,
                2 => p.brake,
                3 => p.steer,
                _ => f64::from(p.gear),
            };
            let (lo, hi) = match i {
                0 => (0., self.peak(value, from, to).max(1.) * 1.08),
                1 | 2 => (0., 100.),
                3 => (-100., 100.),
                _ => (-1., self.peak(value, from, to).max(1.) + 1.),
            };
            let y = |v: f64| lane.bottom() - ((v - lo) / (hi - lo)) as f32 * lane.height();
            let lines = if i == 4 { ((hi - lo).round() as usize).clamp(1, 12) } else { 4 };
            for g in 0..=lines {
                let v = lo + (hi - lo) * g as f64 / lines as f64;
                let gy = y(v);
                let zero = v.abs() < 1e-6 && lo < 0.;
                painter.hline(lane.x_range(), gy, Stroke::new(1.0_f32, if zero { style::argb(0x30FF_FFFF) } else { style::argb(0x14FF_FFFF) }));
                if (g > 0 && g < lines) || i == 4 {
                    painter.text(egui::pos2(plot.left() - 4., gy), egui::Align2::RIGHT_CENTER, format!("{v:.0}"), small.clone(), style::white(0x70));
                }
            }
            painter.text(lane.left_top() + egui::vec2(3., 1.), egui::Align2::LEFT_TOP, L::get(row.label), egui::FontId::proportional(8.), style::white(0x50));
            let clip = painter.with_clip_rect(lane);
            for slot in [1, 0] {
                let trace = &self.traces[slot];
                if trace.points.len() < 10 {
                    continue;
                }
                let begin = trace.points.partition_point(|p| p.d < from).saturating_sub(1);
                let stop = (trace.points.partition_point(|p| p.d <= to) + 1).min(trace.points.len());
                let mut path: Vec<Pos2> = Vec::new();
                for p in sampled(&trace.points[begin..stop], plot.width()).filter(|p| value(p).is_finite()) {
                    let point = Pos2::new(x(p.d), y(value(p)));
                    // The gear is a staircase.
                    if i == 4 {
                        if let Some(last) = path.last().copied() {
                            path.push(Pos2::new(point.x, last.y));
                        }
                    }
                    path.push(point);
                }
                let width = if i == 0 || i == 4 { 1.5_f32 } else { 1.2_f32 };
                let colour = if slot == 1 { row.colours[1].gamma_multiply(0.85) } else { row.colours[0] };
                clip.add(Shape::line(path, Stroke::new(width, colour)));
            }
        }
        // The distance axis.
        let axis_y = plot.bottom() + 2.;
        let span = to - from;
        let step = [10., 25., 50., 100., 250., 500., 1000., 2500.].into_iter().find(|s| span / s <= 10.).unwrap_or(5000.);
        let mut d = (from / step).ceil() * step;
        while d <= to {
            painter.text(egui::pos2(x(d), axis_y + 3.), egui::Align2::CENTER_TOP, format!("{d:.0} m"), small.clone(), style::white(0x70));
            d += step;
        }
        for corner in corners.iter().filter(|c| (from..=to).contains(&f64::from(c.apex))) {
            let active = *selected == Some(corner.label);
            let tint = if active { style::GOLD } else { style::white(0x60) };
            if active {
                let band = egui::Rect::from_x_y_ranges(x(f64::from(corner.start))..=x(f64::from(corner.end)), plot.y_range());
                painter.rect_filled(band.intersect(plot), 0.0, style::GOLD.gamma_multiply(0.10));
            }
            let at = x(f64::from(corner.apex));
            painter.vline(at, plot.y_range(), Stroke::new(1.0_f32, tint.gamma_multiply(0.38)));
            painter.text(
                egui::pos2(at, plot.top()),
                if at > plot.right() - 24. { egui::Align2::RIGHT_TOP } else { egui::Align2::LEFT_TOP },
                format!("T{}", corner.label),
                egui::FontId::proportional(9.0),
                if active { tint } else { style::white(0xB0) },
            );
        }
        if let (Some(a), Some(b), true) = (self.drag_from, drag_to, response.dragged_by(egui::PointerButton::Primary)) {
            let sel = egui::Rect::from_x_y_ranges(x(a.min(b))..=x(a.max(b)), plot.y_range());
            painter.rect_filled(sel, 0., style::white(0x20));
        }
        if (from..=to).contains(&self.cursor) {
            painter.vline(x(self.cursor), plot.y_range(), Stroke::new(1.0_f32, style::argb(0xCCFF_FFFF)));
        }
    }

    /// The highest value of a channel in the visible stretch of both laps.
    fn peak(&self, value: impl Fn(&Sample) -> f64, from: f64, to: f64) -> f64 {
        self.traces
            .iter()
            .flat_map(|l| &l.points)
            .filter(|p| (from..=to).contains(&p.d))
            .map(value)
            .filter(|v| v.is_finite())
            .fold(0.0, f64::max)
    }
}

/// One row of the stacked chart: its label and the colours of lap 1 and lap 2 (C# CreateDefaultRows).
struct Row {
    label: &'static str,
    colours: [Color32; 2],
}
const ROWS: [Row; 5] = [
    Row { label: "ui.chart.label_speed", colours: [Color32::from_rgb(0x00, 0xE5, 0xFF), Color32::from_rgb(0xFF, 0xD9, 0x3D)] },
    Row { label: "ui.chart.label_throttle", colours: [Color32::from_rgb(0x4E, 0xCD, 0xC4), Color32::from_rgb(0xA8, 0xE6, 0x7E)] },
    Row { label: "ui.chart.label_brake", colours: [Color32::from_rgb(0xE6, 0x39, 0x46), Color32::from_rgb(0xFF, 0x9F, 0x43)] },
    Row { label: "ui.chart.label_steer", colours: [Color32::from_rgb(0x6C, 0x5C, 0xE7), Color32::from_rgb(0xFD, 0x79, 0xA8)] },
    Row { label: "ui.chart.label_gear", colours: [Color32::from_rgb(0xFF, 0xD9, 0x3D), Color32::from_rgb(0x74, 0xB9, 0xFF)] },
];
/// The playback speeds of the C# DashJackSpeedSelect.
const SPEEDS: [f64; 7] = [0.1, 0.25, 0.5, 1.0, 2.0, 3.0, 5.0];
/// 1x, the C# SelectedIndex="3".
const NORMAL_SPEED: usize = 3;
fn speed_text(i: usize) -> String {
    format!("{}x", SPEEDS[i.min(SPEEDS.len() - 1)])
}
/// "M:SS" for the time label under the circuit.
fn clock(seconds: f64) -> String {
    let s = seconds.max(0.).floor() as i64;
    format!("{}:{:02}", s / 60, s % 60)
}
fn status(ui: &mut egui::Ui, text: &str) {
    style::wrapped(ui, style::text(text, 9., false, style::white(0x60)));
}
fn card(ui: &mut egui::Ui, fill: Color32, radius: u8, margin: i8, add: impl FnOnce(&mut egui::Ui)) {
    egui::Frame::new().fill(fill).corner_radius(radius).inner_margin(margin).show(ui, |ui| {
        ui.set_min_width(ui.available_width());
        add(ui)
    });
}

/// The panel beside the circuit for one lap at the cursor (where the C# shows its rendered telemetry panel): speed, gear,
/// pedals, steering, clutch, and the tyre and brake temperatures when the game sent them.
fn readout(ui: &mut egui::Ui, traces: &[Lap; 2], slot: usize, distance: f64) {
    let Some(p) = traces[slot].at(distance).filter(|_| traces[slot].points.len() >= 10) else {
        return;
    };
    card(ui, style::argb(0xFF08_0814), 4, 8, |ui| {
        style::label(ui, style::text(L::get(if slot == 0 { "ui.circuit.lap1_label" } else { "ui.circuit.lap2_label" }), 10., true, COLOURS[slot]));
        style::label(ui, style::mono(format!("{:.0} km/h", p.speed), 18., Color32::WHITE));
        style::label(ui, style::text(format!("{} {}", L::get("ui.chart.gear"), p.gear), 11., true, style::GOLD));
        ui.add_space(4.);
        for (key, value, colour) in [
            ("ui.chart.throttle", p.throttle, style::TEAL),
            ("ui.chart.brake", p.brake, style::RED),
            ("ui.jack.clutch", p.clutch, style::white(0xA0)),
        ] {
            style::label(ui, style::text(format!("{} {:.0}%", L::get(key), value), 9., false, style::white(0xA0)));
            let full = ui.available_width();
            style::bar(ui, full, 4., full * (value / 100.).clamp(0., 1.) as f32, colour);
        }
        style::label(ui, style::text(format!("{} {:+.0}%", L::get("ui.chart.steering"), p.steer), 9., false, style::white(0xA0)));
        if p.tyres.is_some() || p.brakes.is_some() {
            ui.add_space(4.);
            egui::Grid::new(("jack-tyres", slot)).spacing([6., 2.]).show(ui, |ui| {
                for (i, key) in ["tyre.fl", "tyre.fr", "tyre.rl", "tyre.rr"].into_iter().enumerate() {
                    ui.vertical(|ui| {
                        style::label(ui, style::text(L::get(key), 8., true, style::white(0x80)));
                        if let Some(t) = p.tyres {
                            let zone = t[i].map(|z| if z.is_finite() { format!("{z:.0}") } else { "—".to_owned() });
                            style::label(ui, style::text(format!("{} °C", zone.join("/")), 8., false, Color32::WHITE));
                        }
                        if let Some(t) = p.brakes.filter(|t| t[i].is_finite()) {
                            style::label(ui, style::text(L::get_args("ui.carlo.car.brake_temp", &[format!("{:.0}", t[i]).into()]), 8., false, style::white(0xA0)));
                        }
                    });
                    if i % 2 == 1 {
                        ui.end_row();
                    }
                }
            });
        }
    });
}
fn corner_at(corners: &[DrawnCorner], distance: f64) -> Option<i32> {
    corners
        .iter()
        .filter(|c| {
            let (from, to) = (f64::from(c.start), f64::from(c.end));
            if from <= to {
                (from..=to).contains(&distance)
            } else {
                distance >= from || distance <= to
            }
        })
        .min_by(|a, b| {
            (f64::from(a.apex) - distance)
                .abs()
                .total_cmp(&(f64::from(b.apex) - distance).abs())
        })
        .map(|t| t.label)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn point(distance: f64, speed: f64) -> LocalLapPositionPoint {
        LocalLapPositionPoint {
            x: distance,
            z: 0.0,
            dist: distance,
            speed,
            throttle: 0.8,
            brake: 0.1,
            ..Default::default()
        }
    }

    #[test]
    fn compares_different_sampling_rates_at_the_same_distance() {
        let a = Lap::from_positions(
            vec![point(0.0, 10.0), point(30.0, 20.0), point(80.0, 30.0)],
            4.0,
        );
        let b = Lap::from_positions(
            vec![point(0.0, 15.0), point(15.0, 15.0), point(90.0, 30.0)],
            4.5,
        );
        let a30 = a.at(30.0).unwrap();
        let b30 = b.at(30.0).unwrap();
        assert_eq!(a30.speed, 72.0);
        assert!((b30.speed - 64.8).abs() < 0.001);
        assert_eq!((a30.throttle, a30.brake), (80.0, 10.0));
        assert_eq!(b30.x, a30.x);
        assert_eq!(a.distance_at_time(2.0), Some(30.0));
        assert_eq!(a.distance_at_time(5.0), Some(80.0));
        assert!(a.at(81.0).is_none());
    }

    #[test]
    fn old_normalized_distance_is_in_metres_and_invalid_points_do_not_block_scrubbing() {
        let mut raw: Vec<_> = (0..=20)
            .map(|i| {
                let mut p = point(f64::from(i) * 10.0, 20.0);
                p.dist = f64::from(i) / 20.0;
                p
            })
            .collect();
        raw.insert(8, raw[7].clone());
        raw.insert(9, point(f64::NAN, 0.0));
        let lap = Lap::from_positions(raw, 10.0);
        let p = lap.at(115.0).unwrap();
        assert!((p.x - 115.0).abs() < 0.001);
        assert!((p.time - 5.75).abs() < 0.001);
        assert_eq!(lap.points.len(), 21);
        assert_eq!(lap.distance_at_time(0.0), Some(0.0));
    }

    #[test]
    fn opening_jack_loads_the_recorded_lap_and_draws_the_map_and_plots() {
        use pitcrew_services::storage::telemetry_models::TelemetryRecord;
        let dir = tempfile::tempdir().unwrap();
        let store = Arc::new(LocalTelemetryStore::new());
        assert!(store.initialize(dir.path().to_str()));
        let id = store
            .start_session(
                "Test circuit",
                "Test GT3",
                "Practice",
                Some("GP"),
                Some("GT3"),
                1000.0,
                Some("Automobilista 2"),
                None,
                None,
                None,
                None,
            )
            .unwrap();
        for sample in 1..=40 {
            let d = sample as f32 * 25.0;
            let position = vec![d, 0.0, (d / 100.0).sin() * 40.0];
            store
                .save_telemetry(&TelemetryRecord {
                    lap: 1,
                    lap_distance: d,
                    world_position: Some(position),
                    speed: 25.0,
                    throttle: 0.6,
                    brake: 0.2,
                    ..Default::default()
                })
                .unwrap();
        }
        store
            .save_lap_time(1, 40.0, None, None, None, true)
            .unwrap();
        store.end_session().unwrap();
        let laps = store.get_lap_times_for_session(id).unwrap();
        let ctx = egui::Context::default();
        let mut view = LapView::default();
        let mut selected = false;
        for _ in 0..100 {
            let output = ctx.run(Default::default(), |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| view.ui(ui, &store, id, &laps));
            });
            if view.traces[0].points.len() == 40 {
                // Three channel traces and the map add at least four paths to the actual egui scene.
                let paths = output
                    .shapes
                    .iter()
                    .filter(|s| matches!(s.shape, Shape::Path(_)))
                    .count();
                assert!(paths >= 4);
                selected = true;
                break;
            }
            thread::sleep(Duration::from_millis(10));
        }
        assert!(
            selected,
            "the selected session's SQLite recording was not presented"
        );
        let p = view.traces[0].at(500.0).unwrap();
        assert_eq!((p.x, p.speed), (500.0, 90.0));
        // Remote and local ids may collide. Reuse a local trace only with
        // an explicit server mapping, even if the lap number also matches.
        let key = LapKey {
            remote: true,
            ..LapKey::new(id, &laps[0])
        };
        assert!(key.load(&store, None).points.is_empty());
        store.store_server_session_id(id, 55).unwrap();
        let mapped = LapKey { session: 55, ..key };
        assert_eq!(mapped.load(&store, None).at(500.).unwrap().speed, 90.);
    }
}

#[cfg(test)]
mod display_tests {
    use super::*;
    fn trace(offset: f64) -> Lap {
        let points = (0..36)
            .map(|i| {
                let a = std::f64::consts::TAU * f64::from(i) / 35.;
                Sample {
                    d: f64::from(i) * 10.,
                    x: offset + 100. * a.cos(),
                    z: 100. * a.sin(),
                    ..Default::default()
                }
            })
            .collect();
        Lap { points }
    }
    #[test]
    fn same_name_on_a_different_physical_layout_never_draws_the_old_reference() {
        assert!(!Loaded::new([None, None], [trace(0.0), trace(0.5)]).incompatible);
        let invalid = Loaded::new([None, None], [trace(0.0), trace(1000.)]);
        assert!(invalid.incompatible);
        assert_eq!(invalid.traces[0].points.len(), 36);
        assert!(invalid.traces[1].points.is_empty());
    }
    #[test]
    fn replay_follows_the_primary_dot_until_panned_and_resumes_on_play_or_zoom() {
        use egui::{Event, Modifiers, PointerButton};
        let ctx = egui::Context::default();
        let mut view = LapView {
            traces: [trace(0.), trace(4.)],
            cursor: 15.5,
            ..Default::default()
        };
        // Feed actual pointer events into the circuit and measure where the cyan dot was painted.
        let render = |view: &mut LapView, events: Vec<Event>| {
            let input = egui::RawInput {
                screen_rect: Some(egui::Rect::from_min_size(Pos2::ZERO, egui::vec2(460., 360.))),
                events,
                ..Default::default()
            };
            let mut centre = Pos2::ZERO;
            let out = ctx.run(input, |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| {
                    let available = ui.available_rect_before_wrap();
                    centre = egui::pos2(available.center().x, available.top() + 150.);
                    view.map(ui, &[], &mut None);
                });
            });
            let marker = out.shapes.iter().find_map(|s| match &s.shape {
                Shape::Circle(c) if c.fill == COLOURS[0] => Some(c.center),
                _ => None,
            }).unwrap();
            (centre, marker.distance(centre))
        };
        let wheel = |delta| Event::MouseWheel {
            unit: egui::MouseWheelUnit::Line,
            delta: egui::vec2(0., delta),
            modifiers: Modifiers::NONE,
        };
        let press = |pos, pressed| Event::PointerButton {
            pos, button: PointerButton::Secondary, pressed, modifiers: Modifiers::NONE,
        };
        let (centre, distance) = render(&mut view, vec![]);
        assert!(distance > 100.);
        // Zooming before playback remains anchored under the pointer.
        assert!(render(&mut view, vec![Event::PointerMoved(centre), wheel(1.)]).1 > 100.);
        view.toggle_playback(0., 350.);
        assert!(render(&mut view, vec![]).1 < 0.01);
        view.cursor = 112.3;
        assert!(render(&mut view, vec![]).1 < 0.01);
        for resume_with_play in [true, false] {
            let moved = centre + egui::vec2(24., 6.);
            render(&mut view, vec![Event::PointerMoved(centre), press(centre, true)]);
            let cursor = view.cursor;
            assert!(render(&mut view, vec![Event::PointerMoved(moved)]).1 > 20.);
            render(&mut view, vec![press(moved, false)]);
            assert!(view.playing);
            assert_eq!(view.cursor, cursor);
            let held = view.camera.pan;
            view.cursor += 25.;
            render(&mut view, vec![]);
            assert_eq!(held, view.camera.pan);
            if resume_with_play {
                view.toggle_playback(0., 350.);
                assert!(!view.playing);
                view.toggle_playback(0., 350.);
                assert!(render(&mut view, vec![]).1 < 0.01);
            } else {
                assert!(render(&mut view, vec![wheel(1.)]).1 < 0.01);
            }
        }
        for _ in 0..3 {
            render(&mut view, vec![wheel(-1.)]);
        }
        assert_eq!(view.camera.pan, egui::Vec2::ZERO);
        assert!(render(&mut view, vec![]).1 > 100.);
    }

    #[test]
    fn rendered_official_turn_number_and_name_are_attached_to_the_shared_distance() {
        use eframe::egui::epaint::Shape;
        let mut view = LapView {
            traces: [trace(0.), trace(1.)],
            ..Default::default()
        };
        let turns = [DrawnCorner {
            label: 7,
            name: "La Source".into(),
            start: 20.,
            apex: 40.,
            end: 60.,
        }];
        let ctx = egui::Context::default();
        let mut selected = corner_at(&turns, 45.);
        assert_eq!(selected, Some(7));
        let out = ctx.run(Default::default(), |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| {
                view.map(ui, &turns, &mut selected);
                view.chart(ui, 0., 350., &turns, &mut selected);
            });
        });
        let labels = out
            .shapes
            .iter()
            .filter_map(|s| match &s.shape {
                Shape::Text(t) => Some(t.galley.text()),
                _ => None,
            })
            .collect::<Vec<_>>();
        assert!(labels.contains(&"T7 La Source"), "{labels:?}");
        assert!(labels.contains(&"T7"));
    }
}
