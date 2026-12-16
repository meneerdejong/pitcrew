//! Measurements are source observations, kept distinct from the recording's joined lap verdict.
mod archives;
pub mod references;
use eframe::egui;
use pitcrew_core::{
    models::{GameState, TelemetryData, TrackLimitTelemetry},
    shared_memory::AcLapValidityJoiner,
};
use pitcrew_services::{
    phrases::L, race::track_limits::ams2_track_geometry_service::Ams2TrackGeometryService,
};
use std::sync::Arc;
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

pub fn code(game: &str) -> &'static str {
    match game {
        "Assetto Corsa" | "AC" => "ac",
        "Automobilista 2" | "AMS2" => "ams2",
        "Assetto Corsa EVO" | "ACE" => "ace",
        "Assetto Corsa Rally" | "ACR" => "acr",
        "Assetto Corsa Competizione" | "ACC" => "acc",
        "Le Mans Ultimate" | "LMU" => "lmu",
        "RaceRoom Racing Experience" | "RR" => "rr",
        "BeamNG.drive" | "BNG" => "bng",
        "Richard Burns Rally" | "RBR" => "rbr",
        "DiRT Rally 2.0" | "DR2" => "dr2",
        _ => "unknown",
    }
}
#[derive(Clone, Debug)]
pub struct Sample {
    game: &'static str,
    received: Instant,
    context: String,
    data: Option<Box<TrackLimitTelemetry>>,
    outside: Option<i32>,
    known: Option<bool>,
    valid: Option<bool>,
    geometry: String,
}
pub struct Measurements {
    ac: AcLapValidityJoiner,
    geometry: Ams2TrackGeometryService,
}
impl Default for Measurements {
    fn default() -> Self {
        Self {
            ac: AcLapValidityJoiner::new(),
            geometry: Ams2TrackGeometryService::new(Arc::new(archives::Archives)),
        }
    }
}
impl Measurements {
    pub fn reset(&mut self) {
        self.ac.reset();
        self.geometry.clear_cache();
    }
    pub fn enrich(
        &mut self,
        f: &mut TelemetryData,
        game: &str,
        csp: Option<TrackLimitTelemetry>,
    ) -> Option<Arc<Sample>> {
        let id = code(game);
        if id != "ac" {
            self.ac.reset();
        }
        if f.replay.as_ref().and_then(|r| r.active) == Some(true)
            || f.game_state != GameState::IngamePlaying
        {
            if matches!(f.game_state, GameState::FrontEnd | GameState::Exited) {
                self.ac.reset();
            }
            f.track_limits = None;
            return None;
        }
        let source = |kind: &str| {
            Box::new(TrackLimitTelemetry {
                source: kind.into(),
                source_version: if f.version == 0 {
                    String::new()
                } else {
                    format!("memory:{}", f.version)
                },
                source_sequence: Some(i64::from(f.sequence_number)),
                observed_at_utc: SystemTime::now()
                    .duration_since(UNIX_EPOCH)
                    .unwrap_or_default()
                    .as_secs_f64(),
                track_id: f.track_name.clone(),
                layout_id: f.track_variation.clone(),
                car_id: f.car_name.clone(),
                ..Default::default()
            })
        };
        let native = (0..=4).contains(&f.tyres_out).then_some(f.tyres_out);
        match id {
            "ac" => {
                let csp = csp.filter(|_| !f.viewing_other_car);
                let joined = self.ac.apply(f, csp.as_ref());
                let mut obs = csp.map(Box::new).unwrap_or_else(|| {
                    let mut obs = source("AC.sharedmemory");
                    obs.wheels_outside = native;
                    obs
                });
                f.lap_invalidated = joined.current_valid == Some(false);
                f.lap_validity_known = Some(joined.current_valid.is_some());
                f.previous_lap_valid = joined.completed_lap_valid;
                obs.joined_lap_validity_known = f.lap_validity_known;
                obs.joined_previous_lap_valid = f.previous_lap_valid;
                f.track_limits = Some(obs);
            }
            "acc" => {
                // ACC reports the current lap, never a joined verdict about the one just finished.
                let obs = f
                    .track_limits
                    .get_or_insert_with(|| source("ACC.sharedmemory"));
                obs.wheels_outside = native;
                obs.lap_valid = Some(!f.lap_invalidated);
            }
            "ams2" => {
                let mut obs = source("AMS2.sharedmemory");
                obs.lap_valid = Some(!f.lap_invalidated);
                obs.channels
                    .insert("ams2.crash_state".into(), f.crash_state as f64);
                for (i, surface) in f.terrain.iter().enumerate() {
                    obs.channels
                        .insert(format!("ams2.terrain_w{i}"), *surface as f64);
                }
                obs.channels
                    .insert("ams2.build".into(), f.build_version as f64);
                f.track_limits = Some(obs);
                if !f.viewing_other_car {
                    self.geometry.enrich(f);
                }
            }
            "ace" | "acr" => {
                if f.track_limits.is_none() {
                    f.track_limits = Some(source(if id == "ace" {
                        "ACE.sharedmemory"
                    } else {
                        "ACR.sharedmemory"
                    }));
                }
                if id == "ace" {
                    if let Some(obs) = f.track_limits.as_mut() {
                        obs.lap_valid = Some(!f.lap_invalidated);
                    }
                }
            }
            _ => {}
        }
        let mut sample = Sample::from_frame(f, game);
        if id == "ams2" {
            sample.geometry = format!("{:?}", self.geometry.status());
        }
        Some(Arc::new(sample))
    }
}
impl Sample {
    /// Recordings already include the source observations. Never run the live joiner or geometry worker on playback.
    pub fn from_frame(f: &TelemetryData, game: &str) -> Self {
        Self {
            game: code(game),
            received: Instant::now(),
            context: format!(
                "{} · {} · {} · {}",
                game, f.track_name, f.track_variation, f.car_name
            ),
            data: f.track_limits.clone(),
            outside: (0..=4).contains(&f.tyres_out).then_some(f.tyres_out),
            known: f.lap_validity_known,
            valid: f
                .lap_validity_known
                .filter(|b| *b)
                .map(|_| !f.lap_invalidated),
            geometry: String::new(),
        }
    }

    #[cfg(test)]
    pub(crate) fn observation(&self) -> Option<&TrackLimitTelemetry> {
        self.data.as_deref()
    }

    fn fresh(&self, now: Instant) -> bool {
        now.saturating_duration_since(self.received) < Duration::from_millis(2500)
    }
}
impl Drop for Measurements {
    fn drop(&mut self) {
        self.geometry.dispose();
    }
}
fn label(key: &str) -> String {
    L::get(&format!("track.measure.{key}"))
}
fn number<N: std::fmt::Display>(n: Option<N>) -> String {
    n.map(|v| v.to_string()).unwrap_or_else(|| label("unknown"))
}
fn decimal(n: Option<f64>) -> String {
    n.filter(|n| n.is_finite())
        .map(|v| {
            format!("{v:.3}")
                .trim_end_matches('0')
                .trim_end_matches('.')
                .replace('.', L::culture().decimal)
        })
        .unwrap_or_else(|| label("unknown"))
}
fn textual(s: Option<&str>) -> String {
    s.filter(|s| !s.trim().is_empty())
        .map(str::to_owned)
        .unwrap_or_else(|| label("unknown"))
}
fn yn(n: Option<bool>) -> String {
    label(match n {
        Some(true) => "yes",
        Some(false) => "no",
        None => "unknown",
    })
}
fn vec3(v: Option<&[f32]>) -> String {
    v.filter(|v| v.len() >= 3 && v[..3].iter().all(|n| n.is_finite()))
        .map(|v| {
            v[..3]
                .iter()
                .map(|n| decimal(Some(*n as f64)))
                .collect::<Vec<_>>()
                .join(" / ")
        })
        .unwrap_or_else(|| label("unknown"))
}
fn window_id() -> egui::Id {
    egui::Id::new("track-measurements-window")
}

pub fn open(ctx: &egui::Context) {
    ctx.data_mut(|d| d.insert_temp(window_id(), true));
    ctx.request_repaint();
}

/// Resolve the current worker and playback at draw time, including after a driver change or seek.
pub fn window(
    ctx: &egui::Context,
    game: Option<&str>,
    live: Option<&Sample>,
    replay: impl FnOnce() -> Option<Arc<Sample>>,
) {
    if !ctx.data(|d| d.get_temp::<bool>(window_id()).unwrap_or_default()) {
        return;
    }
    let playback = replay();
    // A paused recording still shows the selected frame. A stalled live connection goes back to waiting.
    let sample = playback
        .as_deref()
        .or_else(|| live.filter(|s| s.fresh(Instant::now())));
    let title = label("title");
    let mut close = false;
    ctx.show_viewport_immediate(
        egui::ViewportId::from_hash_of("pitcrew-track-measurements"),
        egui::ViewportBuilder::default()
            .with_title(title.clone())
            .with_inner_size([1000., 850.])
            .with_min_inner_size([750., 500.]),
        |ctx, class| {
            if class == egui::ViewportClass::Embedded {
                let mut open = true;
                egui::Window::new(title.clone())
                    .open(&mut open)
                    .show(ctx, |ui| ui_inner(ui, game, sample));
                close = !open;
            } else {
                egui::CentralPanel::default()
                    .frame(
                        egui::Frame::new()
                            .fill(egui::Color32::from_rgb(0x10, 0x18, 0x27))
                            .inner_margin(egui::Margin::same(22)),
                    )
                    .show(ctx, |ui| ui_inner(ui, game, sample));
                close = ctx.input(|i| i.viewport().close_requested());
            }
        },
    );
    if close {
        ctx.data_mut(|d| d.remove::<bool>(window_id()));
    } else {
        ctx.request_repaint_after(std::time::Duration::from_millis(200));
    }
}

fn ui_inner(ui: &mut egui::Ui, game: Option<&str>, sample: Option<&Sample>) {
    let game = game.unwrap_or("");
    let d = sample.and_then(|s| s.data.as_deref());
    use egui::{Color32, RichText};
    let key = match sample.map_or_else(|| code(game), |s| s.game) {
        "rr" | "acc" => "unknown",
        kind => kind,
    };
    let dim = Color32::from_rgb(0xb8, 0xc4, 0xd8);
    let red = Color32::from_rgb(0xe6, 0x39, 0x46);
    ui.visuals_mut().faint_bg_color = Color32::from_rgb(0x1d, 0x2c, 0x43);
    ui.visuals_mut().override_text_color = Some(Color32::WHITE);
    let table = |ui: &mut egui::Ui,
                 name: &str,
                 headers: &[&str],
                 height: f32,
                 body: &mut dyn FnMut(&mut egui::Ui)| {
        ui.add_space(10.);
        ui.label(RichText::new(label(name)).size(14.).strong().color(red));
        egui::Frame::new()
            .fill(Color32::from_rgb(0x16, 0x22, 0x35))
            .inner_margin(6.)
            .show(ui, |ui| {
                egui::ScrollArea::both()
                    .id_salt(name)
                    .max_height(height)
                    .auto_shrink([false, true])
                    .show(ui, |ui| {
                        egui::Grid::new(name)
                            .striped(true)
                            .spacing([14., 6.])
                            .show(ui, |ui| {
                                for key in headers {
                                    ui.strong(label(key));
                                }
                                ui.end_row();
                                body(ui);
                            });
                    });
            });
    };
    egui::ScrollArea::vertical()
        .id_salt("track-measurements")
        .show(ui, |ui| {
            ui.label(
                RichText::new(label(if sample.is_some() {
                    "receiving"
                } else {
                    "waiting"
                }))
                .size(18.)
                .strong()
                .color(red),
            );
            ui.label(sample.map_or(game, |s| &s.context));
            ui.colored_label(dim, L::get(&format!("track.measure.knowledge.{key}")));
            ui.add_space(8.);
            ui.colored_label(Color32::from_rgb(0xff, 0xc7, 0x73), label("caution"));
            table(ui, "observations", &["field", "value"], 380., &mut |ui| {
                let mut row = |key: &str, val: String| {
                    ui.label(label(key));
                    ui.label(val);
                    ui.end_row();
                };
                row("source", textual(d.map(|o| o.source.as_str())));
                row(
                    "sourceVersion",
                    textual(d.map(|o| o.source_version.as_str())),
                );
                row("outside", number(d.and_then(|o| o.wheels_outside)));
                row("outsideNative", number(sample.and_then(|s| s.outside)));
                row("allowed", number(d.and_then(|o| o.allowed_tyres_out)));
                row("penalties", yn(d.and_then(|o| o.penalties_enabled)));
                row("lapValid", yn(d.and_then(|o| o.lap_valid)));
                row("cuts", number(d.and_then(|o| o.lap_cuts)));
                row("lastCuts", number(d.and_then(|o| o.last_lap_cuts)));
                row("recordKnown", yn(sample.and_then(|s| s.known)));
                row("recordValid", yn(sample.and_then(|s| s.valid)));
                row("penaltyType", number(d.and_then(|o| o.penalty_type)));
                row(
                    "penaltyParameter",
                    decimal(d.and_then(|o| o.penalty_parameter)),
                );
                row("steps", decimal(d.and_then(|o| o.limit_steps)));
                row("stepsPenalty", number(d.and_then(|o| o.steps_per_penalty)));
                row("stepsPoint", number(d.and_then(|o| o.steps_per_point)));
                row("numPenalties", number(d.and_then(|o| o.num_penalties)));
                row("pathLateral", decimal(d.and_then(|o| o.path_lateral_m)));
                row("edge", decimal(d.and_then(|o| o.track_edge_m)));
                row("aiLeft", decimal(d.and_then(|o| o.ai_left_m)));
                row("aiRight", decimal(d.and_then(|o| o.ai_right_m)));
                row("geometryKind", textual(d.map(|o| o.geometry_kind.as_str())));
                row(
                    "geometrySource",
                    textual(d.map(|o| o.geometry_source.as_str())),
                );
                row("geometryLeft", decimal(d.and_then(|o| o.geometry_left_m)));
                row("geometryRight", decimal(d.and_then(|o| o.geometry_right_m)));
                row(
                    "geometryLateral",
                    decimal(d.and_then(|o| o.geometry_lateral_m)),
                );
                row("geometryFlag", number(d.and_then(|o| o.geometry_flag)));
                row(
                    "geometryState",
                    textual(sample.map(|s| s.geometry.as_str())),
                );
                row("body", vec3(d.and_then(|o| o.body_size_m.as_deref())));
                row(
                    "sourceClock",
                    decimal(d.and_then(|o| o.source_time_seconds)),
                );
                row("sequence", number(d.and_then(|o| o.source_sequence)));
            });
            table(
                ui,
                "wheels",
                &["wheel", "valid", "surface", "contact", "position", "size"],
                190.,
                &mut |ui| {
                    for (i, w) in d
                        .into_iter()
                        .flat_map(|o| o.wheels.iter())
                        .take(4)
                        .enumerate()
                    {
                        ui.label(i.to_string());
                        ui.label(yn(w.surface_valid));
                        ui.label(format!(
                            "{}/{} · {} · {}",
                            number(w.surface_origin),
                            number(w.surface_section),
                            w.surface_name,
                            number(w.surface_type)
                        ));
                        ui.label(vec3(w.contact_point.as_ref().map(|v| v.as_slice())));
                        ui.label(vec3(w.position.as_ref().map(|v| v.as_slice())));
                        ui.label(format!("{} / {}", decimal(w.width_m), decimal(w.radius_m)));
                        ui.end_row();
                    }
                },
            );
            table(ui, "channels", &["field", "value"], 300., &mut |ui| {
                let mut row = |key: String, value: String| {
                    ui.label(key);
                    ui.label(value);
                    ui.end_row();
                };
                if let Some(obs) = d {
                    for (k, v) in &obs.channels {
                        row(k.clone(), decimal(Some(*v)));
                    }
                    for (i, w) in obs.wheels.iter().take(4).enumerate() {
                        for (k, v) in [
                            ("material1", number(w.contact_material_id1)),
                            ("material2", number(w.contact_material_id2)),
                            ("contactState", yn(w.in_contact)),
                            ("pitlane", yn(w.surface_pitlane)),
                            ("grip", decimal(w.surface_grip)),
                        ] {
                            row(format!("{} {i} · {}", label("wheel"), label(k)), v);
                        }
                        for (k, v) in &w.channels {
                            row(format!("{i} · {k}"), decimal(Some(*v)));
                        }
                    }
                }
            });
            ui.add_space(12.);
            ui.colored_label(dim, label("saved"));
        });
}

#[cfg(test)]
mod tests {
    use super::*;
    fn frame() -> TelemetryData {
        TelemetryData {
            game_state: GameState::IngamePlaying,
            track_name: "Ring".into(),
            car_name: "GT".into(),
            track_variation: "GP".into(),
            laps_completed: 2,
            ..Default::default()
        }
    }
    fn csp(f: &TelemetryData, valid: bool, previous: bool) -> TrackLimitTelemetry {
        let mut v = TrackLimitTelemetry {
            source: "AC.CSP".into(),
            track_id: f.track_name.clone(),
            layout_id: f.track_variation.clone(),
            car_id: f.car_name.clone(),
            lap_valid: Some(valid),
            ..Default::default()
        };
        v.channels
            .insert("ac.csp.lap_count".into(), f.laps_completed as f64);
        v.channels.insert(
            "ac.csp.last_lap_valid".into(),
            if previous { 1. } else { 0. },
        );
        v
    }
    #[test]
    fn measurement_tables_show_source_and_caveats_without_a_game_window() {
        let ctx = egui::Context::default();
        let mut f = frame();
        f.track_limits = Some(Box::new(TrackLimitTelemetry {
            source: "RecordedSource".into(),
            wheels: vec![Default::default(); 4],
            ..Default::default()
        }));
        let sample = Sample::from_frame(&f, "ACC");
        let mut text = String::new();
        for _ in 0..3 {
            let output = ctx.run(Default::default(), |ctx| {
                egui::CentralPanel::default().show(ctx, |ui| ui_inner(ui, None, Some(&sample)));
            });
            for shape in output.shapes {
                if let egui::Shape::Text(t) = shape.shape {
                    text.push_str(t.galley.text());
                }
            }
        }
        for word in [
            label("caution"),
            label("field"),
            label("value"),
            label("saved"),
            "RecordedSource".into(),
        ] {
            assert!(text.contains(&word), "missing {word}");
        }
    }

    #[test]
    fn acc_only_observes_the_current_lap_and_preserves_native_channels() {
        let mut f = frame();
        f.tyres_out = 2;
        f.lap_invalidated = true;
        f.lap_validity_known = None;
        f.previous_lap_valid = Some(true);
        let mut m = Measurements::default();
        let sample = m
            .enrich(&mut f, "Assetto Corsa Competizione", None)
            .unwrap();
        let data = sample.data.as_ref().unwrap();
        assert_eq!(data.source, "ACC.sharedmemory");
        assert_eq!(data.wheels_outside, Some(2));
        assert_eq!(data.lap_valid, Some(false));
        assert_eq!(sample.known, None);
        assert_eq!(f.previous_lap_valid, Some(true));
        f.track_limits.as_mut().unwrap().lap_cuts = Some(7);
        f.tyres_out = 5;
        f.lap_invalidated = false;
        let sample = m.enrich(&mut f, "ACC", None).unwrap();
        let data = sample.data.as_ref().unwrap();
        assert_eq!(data.lap_cuts, Some(7));
        assert_eq!(data.wheels_outside, None);
        assert_eq!(data.lap_valid, Some(true));
        assert!(sample.fresh(sample.received + Duration::from_millis(2499)));
        assert!(!sample.fresh(sample.received + Duration::from_millis(2500)));
    }

    #[test]
    fn ac_joins_a_witnessed_invalid_lap_and_the_previous_verdict_only_at_the_line() {
        let mut m = Measurements::default();
        let mut f = frame();
        let data = csp(&f, false, true);
        m.enrich(&mut f, "Assetto Corsa", Some(data));
        assert!(f.lap_invalidated);
        m.enrich(&mut f, "Assetto Corsa", None);
        assert_eq!(f.lap_validity_known, Some(true));
        assert!(f.lap_invalidated);
        f.laps_completed += 1;
        let data = csp(&f, true, false);
        m.enrich(&mut f, "Assetto Corsa", Some(data));
        assert_eq!(f.previous_lap_valid, Some(false));
        assert!(!f.lap_invalidated);
        assert_eq!(
            f.track_limits.as_ref().unwrap().joined_previous_lap_valid,
            Some(false)
        );
        f.replay = Some(pitcrew_core::models::ReplayTelemetry {
            active: Some(true),
            ..Default::default()
        });
        let data = csp(&f, false, true);
        assert!(m.enrich(&mut f, "Assetto Corsa", Some(data)).is_none());
        assert!(f.track_limits.is_none());
        f.replay = None;
        f.viewing_other_car = true;
        let data = csp(&f, false, true);
        m.enrich(&mut f, "Assetto Corsa", Some(data));
        assert_eq!(f.track_limits.as_ref().unwrap().source, "AC.sharedmemory");
    }
    #[test]
    fn ams2_reports_four_surfaces_and_evo_leaves_the_unreliable_tyre_count_unknown() {
        let mut m = Measurements::default();
        let mut f = frame();
        f.viewing_other_car = true;
        f.terrain = [3, 4, 5, 6];
        f.lap_invalidated = true;
        m.enrich(&mut f, "Automobilista 2", None);
        let o = f.track_limits.as_ref().unwrap();
        assert_eq!(o.lap_valid, Some(false));
        assert_eq!(o.channels["ams2.terrain_w3"], 6.);
        f.track_limits = None;
        f.tyres_out = 0;
        m.enrich(&mut f, "Assetto Corsa EVO", None);
        let o = f.track_limits.as_ref().unwrap();
        assert_eq!(o.wheels_outside, None);
        assert_eq!(o.lap_valid, Some(false));
        f.track_limits = None;
        m.enrich(&mut f, "ACR", None);
        assert_eq!(f.track_limits.as_ref().unwrap().lap_valid, None);
        f.game_state = GameState::FrontEnd;
        assert!(m.enrich(&mut f, "AC", None).is_none());
    }
}
