//! Debug-only presentation of instruments. A demo never starts the telemetry worker or opens a driver database.
use super::{brake_meter, egui, resources, Gauges, ModeChoice, ModeSnapshot, Snapshot, NAVY};
use crate::live::{FrameStatus, LiveStatus};
use std::time::{Duration, Instant};

const MODES: [ModeChoice; 4] = [
    ModeChoice::Race,
    ModeChoice::Drift,
    ModeChoice::Destruction,
    ModeChoice::Rally,
];

fn demo_brake(t: f32) -> Option<pitcrew_core::coaching::BrakeMeterState> {
    use pitcrew_core::coaching::{BrakeMeterPhase, BrakeMeterState, BrakeTraceSource};
    if t < 9. {
        return None;
    }
    let progress = ((t - 9.6) / 1.65).clamp(0., 1.);
    let target = 0.9 * (1. - progress);
    let phase = if progress == 0. {
        BrakeMeterPhase::Approach
    } else if progress < 1. {
        BrakeMeterPhase::Braking
    } else {
        BrakeMeterPhase::Result
    };
    let pressure = if phase == BrakeMeterPhase::Braking {
        (target + 0.075 * (t * 6.).sin()).clamp(0., 1.)
    } else {
        0.
    };
    Some(BrakeMeterState {
        phase,
        turn: 1,
        source: BrakeTraceSource::Reference,
        pressure,
        target,
        progress,
        low: (target - 0.07).max(0.),
        high: target + 0.07,
        next: (target - 0.18).max(0.),
        score: 0.78,
    })
}

struct Demo {
    start: Instant,
    fixed: Option<ModeChoice>,
    mini: bool,
}

impl eframe::App for Demo {
    fn update(&mut self, ctx: &egui::Context, _: &mut eframe::Frame) {
        let elapsed = self.start.elapsed().as_secs_f32();
        let mode = self.fixed.unwrap_or(MODES[(elapsed / 14.) as usize % 4]);
        let t = if self.fixed.is_some() {
            elapsed
        } else {
            elapsed % 14.
        };
        let cycle = t % 12.;
        let remaining = 1450. - t % 1450.;
        let mut gauges = Gauges {
            position: 4,
            participants: 23,
            session: pitcrew_core::models::SessionState::Race,
            fuel: super::fuel::Fuel {
                litres: Some(remaining / 50.),
                laps: Some(remaining / 120.),
                seconds: Some(remaining as u32),
            },
            gear: (1 + (cycle / 1.8) as i32).min(6),
            rpm: 6000. + 2600. * (cycle % 1.8) / 1.8,
            gap_ahead: Some(1.2 + 0.3 * t.sin()),
            gap_behind: Some(0.8 + 0.2 * t.cos()),
            ..Default::default()
        };
        gauges.rpm_ratio = (gauges.rpm / 8500.).min(1.);
        for wheel in 0..4 {
            let phase = 0.8 * t + wheel as f32;
            gauges.tyre_zones[0][wheel] = 82. + 12. * phase.sin();
            gauges.tyre_zones[1][wheel] = 86. + 10. * (phase + 0.7).sin();
            gauges.tyre_zones[2][wheel] = 80. + 14. * (phase + 1.4).sin();
            gauges.tyre_temp[wheel] = gauges.tyre_zones[1][wheel];
            gauges.brake_temp[wheel] = 380. + 220. * (1.3 * t + wheel as f32).sin().max(0.);
        }
        let trainer = mode == ModeChoice::Race;
        let pedals = (0..50)
            .map(|i| {
                let phase = (t - (49 - i) as f32 * 0.1).max(0.) % 12.;
                if trainer {
                    if let Some(m) = demo_brake(phase) {
                        return [0., m.pressure];
                    }
                }
                [
                    if phase % 1.8 > 1.62 { 0.2 } else { 1. },
                    if phase > 10.8 { 0.85 } else { 0. },
                ]
            })
            .collect();
        let snapshot = Snapshot {
            brake_trainer: trainer,
            brake_meter: demo_brake(cycle).filter(|_| trainer),
            gauges,
            pedals,
            mode: ModeSnapshot::preview(mode, t),
            delta: Some((0.5 * t).sin()),
            live: LiveStatus {
                game: None,
                connected: false,
                frame: Some(FrameStatus {
                    track: "Spa-Francorchamps".into(),
                    car: "GT3".into(),
                    lap: 1,
                    sector: 1,
                    speed_kph: 100. + 6. * cycle,
                    lap_time: t,
                }),
            },
            ..Default::default()
        };
        egui::CentralPanel::default()
            .frame(egui::Frame::NONE.fill(NAVY).inner_margin(8.))
            .show(ctx, |ui| {
                brake_meter::with_instruments(ui, &snapshot, self.mini)
            });
        ctx.request_repaint_after(Duration::from_millis(33));
    }
}

pub(super) fn run(args: &[String]) -> Result<(), String> {
    let (mini, args) = match args {
        [first, rest @ ..] if first == "--full" => (false, rest),
        _ => (true, args),
    };
    let fixed = match args {
        [] => None,
        [name] => Some(match name.as_str() {
            "race" => ModeChoice::Race,
            "drift" => ModeChoice::Drift,
            "destruction" => ModeChoice::Destruction,
            "rally" => ModeChoice::Rally,
            _ => return Err("--hud-demo [--full] [race|drift|destruction|rally]".into()),
        }),
        _ => return Err("--hud-demo [--full] [race|drift|destruction|rally]".into()),
    };
    let selected = resources::data_root()
        .ok()
        .and_then(|root| std::fs::read_to_string(root.join("language")).ok());
    resources::initialize_tool_language(selected.as_deref().map(str::trim).unwrap_or("en"));
    let options = eframe::NativeOptions {
        viewport: egui::ViewportBuilder::default()
            .with_inner_size([
                if mini { 410. } else { 880. },
                84. + brake_meter::row_height(mini, fixed.is_none_or(|m| m == ModeChoice::Race)),
            ])
            .with_resizable(false),
        ..Default::default()
    };
    eframe::run_native(
        "PitCrew RUST · HUD demo",
        options,
        Box::new(move |cc| {
            super::install_fonts(&cc.egui_ctx);
            Ok(Box::new(Demo {
                start: Instant::now(),
                fixed,
                mini,
            }))
        }),
    )
    .map_err(|e| e.to_string())
}
