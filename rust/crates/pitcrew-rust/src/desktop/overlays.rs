mod dashboard;
mod headset;
mod host;
pub(super) mod texture;

use super::{brake_meter, Snapshot};
use eframe::egui;
use pitcrew_core::shared_memory::process_check;
use pitcrew_services::phrases::L;
use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;
use std::path::Path;
use std::sync::atomic::Ordering;
use std::time::{Duration, Instant};

#[derive(Clone, Debug, Serialize, Deserialize, PartialEq)]
#[serde(default)]
struct Options {
    #[serde(rename = "Enabled")]
    enabled: bool,
    #[serde(rename = "OverlayWidthMeters")]
    width: f32,
    #[serde(rename = "OverlayDistance")]
    distance: f32,
    #[serde(rename = "OverlayHeightOffset")]
    height: f32,
    #[serde(rename = "OverlayAlpha")]
    alpha: f32,
    #[serde(rename = "AutoSwitchAudio")]
    auto_audio: bool,
    #[serde(rename = "WorldLocked")]
    world: bool,
    #[serde(rename = "MiniHudMode")]
    mini: bool,
    #[serde(rename = "DesktopHudEnabled")]
    desktop: bool,
    #[serde(rename = "DashboardEnabled")]
    dashboard: bool,
    #[serde(rename = "DashboardWidthMeters")]
    dashboard_width: f32,
    // Preserve remaining preferences from the product client.
    #[serde(flatten)]
    other: BTreeMap<String, serde_json::Value>,
}
impl Default for Options {
    fn default() -> Self {
        Self {
            enabled: true,
            width: 0.8,
            distance: 2.,
            height: -0.3,
            alpha: 0.8,
            auto_audio: false,
            world: true,
            mini: false,
            desktop: false,
            dashboard: true,
            dashboard_width: 1.5,
            other: Default::default(),
        }
    }
}
impl Options {
    fn load(root: &Path) -> Self {
        let mut o: Self = std::fs::read(root.join("vr_settings.json"))
            .ok()
            .and_then(|b| serde_json::from_slice(&b).ok())
            .unwrap_or_default();
        o.dashboard_width = o.dashboard_width.clamp(0.2, 5.);
        o.width = o.width.clamp(0.1, 5.);
        o.distance = o.distance.clamp(0.3, 5.);
        o.height = o.height.clamp(-2., 2.);
        o.alpha = o.alpha.clamp(0., 1.);
        o
    }
    fn save(&self, root: &Path) -> std::io::Result<()> {
        crate::resources::save_setting(
            root,
            "vr_settings.json",
            &serde_json::to_string_pretty(self)?,
        )
    }
}

pub(super) struct Overlays {
    options: Options,
    host: Option<host::Host>,
    next_probe: Instant,
    recenter: bool,
    error: Option<String>,
    panel: dashboard::Panel,
    headset: headset::Audio,
    profile: Option<i32>,
}
impl Overlays {
    pub fn load(root: &Path) -> Self {
        Self {
            options: Options::load(root),
            host: None,
            next_probe: Instant::now(),
            recenter: false,
            error: None,
            panel: Default::default(),
            headset: Default::default(),
            profile: None,
        }
    }
    fn persist(&mut self, root: &Path) {
        if let Err(e) = self.options.save(root) {
            self.error = Some(e.to_string());
        }
    }
    /// The settings of the HUD outside the main window. `vr` false: the separate HUD window and the mini HUD, for the
    /// "HUD & window" section of the General tab. `vr` true: the C# VR tab (TAB 5), the overlay and its place on the
    /// left, the status on the right.
    pub fn settings(&mut self, ui: &mut egui::Ui, root: &Path, vr: bool) {
        use crate::account::look;
        let before = self.options.clone();
        let white = |t: String| egui::RichText::new(t).size(11.).color(egui::Color32::WHITE);
        if !vr {
            ui.checkbox(&mut self.options.desktop, white(L::get("ui.hud.separate_window")));
            ui.checkbox(&mut self.options.mini, white(L::get("ui.hud.tooltip_mini")));
        } else {
            let active = self.host.as_ref().is_some_and(|h| h.connected.load(Ordering::Acquire));
            look::columns(ui, |ui, column| {
                if column == 1 {
                    look::header(ui, L::get("x.vr_status"), look::RED);
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 6.;
                        look::dot(ui, 10., if active { look::TEAL } else { look::CORAL });
                        ui.label(
                            egui::RichText::new(L::get(if active {
                                "ui.vr.status_connected"
                            } else {
                                "ui.vr.status_not_detected"
                            }))
                            .size(11.)
                            .color(if active { egui::Color32::WHITE } else { look::white(0x80) }),
                        );
                    });
                    self.headset.ui(ui, &mut self.options.auto_audio);
                    if let Some(err) = &self.error {
                        ui.add_space(4.);
                        look::colored(ui, err, 10., look::CORAL);
                    }
                    return;
                }
                look::header(ui, L::get("x.vr_overlay"), look::RED);
                ui.checkbox(&mut self.options.enabled, white(crate::resources::caption(ui, L::get("x.enable_vr_overlay"))));
                ui.add_space(4.);
                ui.add_enabled_ui(self.options.enabled, |ui| {
                    ui.checkbox(&mut self.options.dashboard, white(L::get("x.dashboard_in_the_steamvr_menu")));
                    if self.options.dashboard {
                        // PitCrew RUST: the width of the dashboard panel, and how to type in it.
                        slider(ui, &L::get("x.size"), &mut self.options.dashboard_width, 0.2..=5., |v| format!("{v:.1}m"));
                        look::text(ui, L::get("ui.linux.vr_dashboard_input_hint"), 9., 0x60);
                    }
                    look::rule(ui, 4., 12.);
                    look::header(ui, L::get("x.overlay_position"), look::TEAL);
                    slider(ui, &L::get("x.size"), &mut self.options.width, 0.4..=1.5, |v| format!("{v:.1}m"));
                    slider(ui, &L::get("x.distance"), &mut self.options.distance, 1.0..=5.0, |v| format!("{v:.1}m"));
                    slider(ui, &L::get("x.height_offset"), &mut self.options.height, -1.0..=1.0, |v| format!("{v:.1}m"));
                    slider(ui, &L::get("x.transparency"), &mut self.options.alpha, 0.2..=1.0, |v| {
                        format!("{:.0}%", v * 100.)
                    });
                    // PitCrew RUST: the overlay stays where it is in the room, or moves with the head.
                    ui.checkbox(&mut self.options.world, white(L::get("ui.linux.vr_world_locked")));
                    ui.add_space(4.);
                    if ui
                        .add_enabled_ui(active, |ui| {
                            look::button(ui, L::get("x.reposition_overlay"), look::white(0x30), egui::Color32::WHITE)
                        })
                        .inner
                        .on_hover_text(L::get("x.move_the_overlay_to_your_current_vr_view"))
                        .clicked()
                    {
                        self.recenter = true;
                    }
                });
            });
        }
        if before.dashboard != self.options.dashboard || before.enabled != self.options.enabled {
            self.panel.close();
            if let Some(h) = &self.host {
                h.panel(|m| m.clear());
            }
        }
        if before != self.options {
            self.persist(root);
            if before.enabled != self.options.enabled {
                self.error = None;
                self.next_probe = Instant::now();
            }
        }
        /// A C# VR slider: the label above, the slider with its value on the right. A value saved outside the range
        /// the C# offers stays as it is until the slider is moved.
        fn slider(
            ui: &mut egui::Ui,
            label: &str,
            value: &mut f32,
            range: std::ops::RangeInclusive<f32>,
            show: impl Fn(f32) -> String,
        ) {
            look::text(ui, label, 10., 0x80);
            ui.horizontal(|ui| {
                ui.spacing_mut().slider_width = (ui.available_width() - 50.).max(60.);
                ui.add(
                    egui::Slider::new(value, range)
                        .show_value(false)
                        .clamping(egui::SliderClamping::Edits),
                );
                look::text(ui, show(*value), 9., 0x80);
            });
            ui.add_space(4.);
        }
    }
    pub fn raw(&mut self, ctx: &egui::Context, raw: &mut egui::RawInput, profile: Option<i32>) {
        if profile != self.profile {
            self.profile = profile;
            self.panel.close();
            if let Some(host) = &self.host {
                host.panel(|m| m.clear());
            }
        }
        if !self.options.enabled || !self.options.dashboard {
            self.panel.raw(ctx, raw, None);
            return;
        }
        if let Some(h) = &self.host {
            h.panel(|m| self.panel.raw(ctx, raw, Some(m)));
        } else {
            self.panel.raw(ctx, raw, None);
        }
    }
    pub fn finish_input(&mut self, ctx: &egui::Context) {
        if let Some(h) = &self.host {
            h.panel(|m| self.panel.keyboard(ctx, m));
        }
    }
    pub fn update(&mut self, ctx: &egui::Context, s: &Snapshot, root: &Path,hud_scale:i32) {
        if self.options.desktop {
            let close = ctx.show_viewport_immediate(
                egui::ViewportId::from_hash_of("pitcrew-separate-hud"),
                egui::ViewportBuilder::default()
                    .with_title("PitCrew HUD")
                    .with_inner_size(if self.options.mini {
                        [475.*hud_scale as f32/100., 130.*hud_scale as f32/100.]
                    } else {
                        [880.*hud_scale as f32/100., 160.*hud_scale as f32/100.]
                    })
                    .with_min_inner_size([300., 120.])
                    .with_always_on_top()
                    .with_taskbar(false)
                    .with_active(false),
                |ctx, class| {
                    if class == egui::ViewportClass::Embedded {
                        let mut open = true;
                        egui::Window::new("PitCrew HUD")
                            .open(&mut open)
                            .show(ctx, |ui|super::scale::at(ui,hud_scale,"separate-scale",|ui| brake_meter::with_instruments(ui, s, self.options.mini)));
                        !open
                    } else {
                        egui::CentralPanel::default()
                            .show(ctx, |ui|super::scale::at(ui,hud_scale,"separate-scale",|ui| brake_meter::with_instruments(ui, s, self.options.mini)));
                        ctx.input(|i| i.viewport().close_requested())
                    }
                },
            );
            if close {
                self.options.desktop = false;
                self.persist(root);
            }
        }
        if !self.options.enabled {
            self.headset.update(false, self.options.auto_audio);
            if self.host.is_some() {
                self.panel.close();
            }
            self.host = None;
            return;
        }
        if let Some(host) = &mut self.host {
            if let Some(result) = host.outcome() {
                self.error = result
                    .err()
                    .map(|e| format!("{} · {e}", L::get("ui.vr.overlay_init_failed")));
                self.panel.close();
                self.host = None;
                self.next_probe = Instant::now() + Duration::from_secs(5);
            } else {
                host.update(s, &self.options, std::mem::take(&mut self.recenter));
                if self.options.dashboard {
                    host.panel(|m| self.panel.update(ctx, m));
                }
            }
        } else if Instant::now() >= self.next_probe {
            self.next_probe = Instant::now() + Duration::from_secs(5);
            if process_check::any_running(["vrserver"]) {
                match host::Host::spawn(&self.options) {
                    Ok(host) => {
                        host.update(s, &self.options, false);
                        self.host = Some(host);
                        self.error = None;
                    }
                    Err(e) => {
                        self.error = Some(format!("{} · {e}", L::get("ui.vr.overlay_init_failed")))
                    }
                }
            }
        }
        let active = self.host.as_ref().is_some_and(|h| h.connected.load(Ordering::Acquire));
        self.headset.update(active, self.options.auto_audio);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn loads_existing_geometry_and_preserves_unrelated_preferences() {
        let t = tempfile::tempdir().unwrap();
        std::fs::write(t.path().join("vr_settings.json"),r#"{"Enabled":false,"OverlayWidthMeters":99,"MiniHudMode":true,"DashboardEnabled":false,"AutoSwitchAudio":true,"Extra":7}"#).unwrap();
        let mut o = Options::load(t.path());
        assert_eq!(o.width, 5.);
        assert!(!o.enabled && o.mini);
        o.desktop = true;
        o.save(t.path()).unwrap();
        let restored = Options::load(t.path());
        assert!(restored.desktop);
        assert!(!restored.dashboard);
        assert!(restored.auto_audio);
        assert_eq!(restored.other["Extra"], 7);
    }
    #[test]
    fn renders_game_instruments_from_the_snapshot_only() {
        use crate::live::FrameStatus;
        let mut s = Snapshot::default();
        let empty = texture::render(&s, false);
        s.live.frame = Some(FrameStatus {
            track: "Spa".into(),
            car: "GT".into(),
            lap: 2,
            sector: 1,
            speed_kph: 183.,
            lap_time: 74.125,
        });
        s.gauges.throttle = 0.5;
        let live = texture::render(&s, false);
        assert_eq!(live.len(), (texture::WIDTH * texture::HEIGHT * 4) as usize);
        assert_ne!(empty, live);
        let y = 88 * texture::WIDTH as usize * 4;
        assert_eq!(&live[y..y + 4], &[23, 184, 144, 255]);
        assert_ne!(texture::render(&s, true), live);
    }
}
