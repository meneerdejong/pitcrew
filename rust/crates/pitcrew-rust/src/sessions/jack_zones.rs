//! Jack's braking zone table in WPF. Each local row needs at least two valid,
//! braked passages. A server table, when present, uses the server's zone order.
use eframe::egui;
use pitcrew_services::{analysis::session_corners::SessionCorners, phrases::L};
use serde_json::Value;

pub(super) struct Zone {
    pub(super) turn: Option<(i32, String)>,
    pub(super) entry: f32,
    pub(super) minimum: f32,
    pub(super) pressure: f32,
}
pub(super) fn remote(data: &Value) -> Vec<Zone> {
    let d = data
        .get("analysis_json")
        .filter(|v| v.is_object())
        .unwrap_or(data);
    let list = d
        .get("braking_zones")
        .or_else(|| d.get("driving_metrics")?.get("braking_zones"));
    list.and_then(Value::as_array)
        .into_iter()
        .flatten()
        .filter_map(|row| {
            let get = |key: &str| {
                let v = row.get(key)?;
                v.as_f64()
                    .map(|n| n as f32)
                    .or_else(|| v.as_str()?.parse().ok())
                    .filter(|n| n.is_finite())
            };
            Some(Zone {
                turn: None,
                entry: get("entry_speed")?,
                minimum: get("min_speed")?,
                pressure: get("brake_pressure")?,
            })
        })
        .take(7)
        .collect()
}
pub(super) fn local(measured: &SessionCorners) -> Vec<Zone> {
    let mut sums = std::collections::BTreeMap::new();
    for run in measured.runs.iter().filter(|r| r.valid() && r.braked()) {
        let entry = run.entry_speed * 3.6;
        let minimum = run.min_speed_kph();
        let pressure = run.peak_brake * 100.;
        if ![entry, minimum, pressure].iter().all(|n| n.is_finite()) {
            continue;
        }
        let (count, totals) = sums.entry(run.turn_number).or_insert((0_u32, [0_f64; 3]));
        *count += 1;
        for (sum, n) in totals.iter_mut().zip([entry, minimum, pressure]) {
            *sum += f64::from(n);
        }
    }
    sums.into_iter()
        .filter(|(_, r)| r.0 >= 2)
        .take(6)
        .map(|(number, (count, totals))| {
            let info = measured.map.turns.iter().find(|t| t.number == number);
            let turn = Some(info.map_or((number, String::new()), |t| {
                (t.label(), t.name.clone().unwrap_or_default())
            }));
            let [entry, minimum, pressure] = totals.map(|s| (s / f64::from(count)) as f32);
            Zone {
                turn,
                entry,
                minimum,
                pressure,
            }
        })
        .collect()
}
/// BRAKING ZONES (the C# DashJackBrakingPanel): where, entry and minimum speed, and the brake pressure with its bar.
pub(super) fn show(ui: &mut egui::Ui, zones: &[Zone]) {
    use super::style::{self, argb, white, CYAN, GOLD, RED, SOFT_RED};
    if zones.is_empty() {
        return;
    }
    let widths = [95., 105., 105.];
    style::card(ui, argb(0x10FF_FFFF), 8, (12, 10), None, Some(argb(0x18FF_FFFF)), |ui| {
        style::label(ui, style::text(L::get("x.braking_zones"), 10., true, GOLD));
        ui.add_space(8.);
        ui.horizontal(|ui| {
            ui.spacing_mut().item_spacing.x = 0.;
            ui.add_space(8.);
            style::cell(ui, widths[0], |_| {});
            for (w, key) in widths[1..].iter().zip(["x.entry", "x.apex"]) {
                style::cell(ui, *w, |ui| {
                    style::label(ui, style::text(L::get(key), 9., true, white(0x70)));
                });
            }
            style::label(ui, style::text(L::get("x.brake"), 9., true, white(0x70)));
        });
        for (i, z) in zones.iter().enumerate() {
            let name = match &z.turn {
                Some((n, name)) if !name.is_empty() => format!("T{n} {name}"),
                Some((n, _)) => L::get_args("ui.jack.corner", &[(*n).into()]),
                None => L::get_args("ui.jack.zone", &[(i + 1).into()]),
            };
            style::card(ui, argb(0x1200_0000), 4, (8, 5), None, None, |ui| {
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 0.;
                    style::cell(ui, widths[0], |ui| {
                        style::label(ui, style::text(name, 10., true, egui::Color32::WHITE));
                    });
                    style::cell(ui, widths[1], |ui| {
                        style::label(ui, style::mono(format!("{:.0} km/h", z.entry), 10., CYAN));
                    });
                    style::cell(ui, widths[2], |ui| {
                        style::label(ui, style::mono(format!("{:.0} km/h", z.minimum), 10., GOLD));
                    });
                    style::cell(ui, 42., |ui| {
                        style::label(ui, style::mono(format!("{:.0}%", z.pressure), 10., SOFT_RED));
                    });
                    style::bar(ui, 120., 6., (z.pressure * 1.2).clamp(6., 120.), RED);
                });
            });
            ui.add_space(3.);
        }
    });
    ui.add_space(12.);
}
