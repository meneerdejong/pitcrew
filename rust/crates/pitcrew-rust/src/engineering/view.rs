//! Carlo's page as the C# "DASH TAB 2: Carlo - Setup" (MainWindow.xaml), top part: the header, the race plan, the
//! strategy, the setup advice of the last stint and the setup test. The session's summary and setup panels below it
//! come from the session list (`session_advice`), the setup options at the end from the garage.
use super::style::{self, Card, GOLD, RED, TEAL};
use super::*;
use eframe::egui::{self, Color32, RichText};
use pitcrew_core::setup::{
    setup_options, CarSetupProfile, SetupAdvice, SetupParam, Symptom,
};
use pitcrew_core::strategy::{
    CompoundKind, FuelSourceKind, PlannedStop, RaceLength, WeatherForecast,
};
use pitcrew_services::phrases::{dotnet::FmtArg, CarloPhrases};

pub(crate) fn ui(
    ui: &mut egui::Ui,
    controls: &Link,
    store: &LocalTelemetryStore,
    live: Option<&Live>,
    car: Option<&CarSetupProfile>,
) {
    let (here, plan, use_calendar, calendar, test, error) = {
        let c = lock(controls);
        (
            c.here.clone(),
            c.effective(),
            c.use_calendar,
            c.calendar.clone(),
            c.last_test.clone(),
            c.error.clone(),
        )
    };
    // The header: "Carlo — race engineer" on #144ECDC4 with the teal bar.
    Card::new()
        .fill(style::alpha(TEAL, 0x14))
        .bar(TEAL)
        .radius(4)
        .padding(10, 6)
        .below(10.)
        .show(ui, |ui| {
            ui.label(style::text(L::get("x.carlo_race_engineer"), 12., TEAL).strong());
        });
    if let Some(err) = error {
        style::wrap(ui, err, 11., Color32::LIGHT_RED);
    }
    plan_card(ui, controls, store, &here, plan, use_calendar, calendar);
    strategy_card(ui, live.and_then(|v| v.snapshot.as_deref()));
    advice_card(ui, live, car);
    test_card(ui, live.and_then(|v| v.test.as_ref()).or(test.as_ref()));
}

/// The race plan: what Carlo has to know of the race. From the championship round on this track when there is one
/// (then only to read), else what the driver fills in here.
fn plan_card(
    ui: &mut egui::Ui,
    controls: &Link,
    store: &LocalTelemetryStore,
    here: &str,
    mut plan: RacePlan,
    mut use_calendar: bool,
    calendar: Option<Calendar>,
) {
    let from_calendar = calendar.as_ref().filter(|_| use_calendar);
    let source = match from_calendar {
        Some(c) => L::get_args(
            "ui.carlo.plan_from_champ",
            &[c.round.into(), c.track.as_str().into()],
        ),
        None if plan.is_set() => L::get("ui.carlo.plan_manual"),
        None => L::get("ui.carlo.plan_enter_length"),
    };
    let locked = from_calendar.is_some();
    Card::new().outline(style::white(0x1A)).show(ui, |ui| {
        ui.horizontal(|ui| {
            ui.label(style::text(L::get("x.race_plan"), 10., TEAL).strong());
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                egui::Frame::new()
                    .fill(style::alpha(TEAL, 0x18))
                    .corner_radius(4)
                    .inner_margin(egui::Margin::symmetric(8, 2))
                    .show(ui, |ui| {
                        ui.add(egui::Label::new(style::text(source, 9., TEAL).strong()).truncate());
                    });
            });
        });
        ui.add_space(8.);
        let old = plan.clone();
        ui.add_enabled_ui(!locked, |ui| fields(ui, &mut plan));
        if old != plan && !locked {
            let mut c = lock(controls);
            if !(c.use_calendar && c.calendar.is_some()) {
                c.save_manual(store, here, plan);
            }
        }
        ui.add_space(4.);
        if ui
            .checkbox(
                &mut use_calendar,
                style::text(L::get("x.take_from_the_championship_calendar_if_i"), 10., style::white(0x80)),
            )
            .changed()
        {
            lock(controls).set_calendar(store, use_calendar);
        }
    });
}

/// One field of the plan: a Border #14000000 with a #18FFFFFF outline, rounded 6, padding 8,5.
fn chip(ui: &mut egui::Ui, add: impl FnOnce(&mut egui::Ui)) {
    // A Frame only knows its width after layout. Give the wrapping parent its
    // measured width up front, so a whole translated control moves to the next row.
    let id = ui.next_auto_id().with("plan-field-size");
    let last = ui.data(|d| d.get_temp::<egui::Vec2>(id));
    let size = last.unwrap_or(egui::vec2(260., 30.));
    let response = ui.allocate_ui_with_layout(size, egui::Layout::left_to_right(egui::Align::Center), |ui| {
        ui.style_mut().wrap_mode = Some(egui::TextWrapMode::Extend);
        egui::Frame::new()
            .fill(style::black(0x14))
            .stroke(egui::Stroke::new(1.0_f32, style::white(0x18)))
            .corner_radius(6)
            .inner_margin(egui::Margin::symmetric(8, 5))
            .show(ui, |ui| {
                ui.spacing_mut().item_spacing.x = 6.;
                add(ui)
            })
    });
    let measured = response.inner.response.rect.size();
    if last.is_none_or(|old| (old - measured).length() > 0.5) {
        ui.data_mut(|d| d.insert_temp(id, measured));
        ui.ctx().request_discard("measure race plan controls");
    }
}
fn caption(ui: &mut egui::Ui, key: &str) {
    ui.label(style::text(L::get(key), 11., style::white(0xA0)));
}
fn tick(ui: &mut egui::Ui, value: &mut bool, key: &str) {
    ui.checkbox(value, style::text(L::get(key), 11., style::white(0xC0)));
}
/// A TextBox for a whole number (Consolas, the given width): what does not parse counts as 0, as int.TryParse.
fn number_box(ui: &mut egui::Ui, salt: &str, value: &mut i32, width: f32) {
    let id = ui.id().with(("carlo-number", salt));
    let mut text = ui
        .data_mut(|d| d.get_temp::<String>(id))
        .unwrap_or_else(|| value.to_string());
    let response = ui.add(
        egui::TextEdit::singleline(&mut text)
            .id(id.with("edit"))
            .desired_width(width)
            .font(egui::TextStyle::Monospace)
            .char_limit(6),
    );
    if response.changed() {
        *value = text.trim().parse::<i32>().unwrap_or(0).max(0);
    } else if !response.has_focus() && text.trim().parse::<i32>().unwrap_or(0).max(0) != *value {
        text = value.to_string();
    }
    ui.data_mut(|d| d.insert_temp(id, text));
}
fn combo<T: PartialEq + Copy>(
    ui: &mut egui::Ui,
    salt: &str,
    width: f32,
    value: &mut T,
    options: &[(T, String)],
) {
    let shown = options
        .iter()
        .find(|o| o.0 == *value)
        .map(|o| o.1.clone())
        .unwrap_or_default();
    egui::ComboBox::from_id_salt(("carlo-plan", salt))
        .width(width)
        .selected_text(style::text(shown, 10., Color32::WHITE))
        .show_ui(ui, |ui| {
            for (v, label) in options {
                ui.selectable_value(value, *v, label.as_str());
            }
        });
}
const MULTIPLIERS: [f32; 9] = [0., 0.5, 1., 2., 3., 4., 5., 6., 7.];
/// The multiplier in the list nearest to the plan's (SelectMultiplier).
fn nearest(value: f32) -> f32 {
    MULTIPLIERS
        .iter()
        .copied()
        .min_by(|a, b| (a - value).abs().total_cmp(&(b - value).abs()))
        .unwrap_or(1.)
}
fn multiplier_label(m: f32) -> String {
    if m == 0. {
        L::get("ui.carlo.mult_off")
    } else {
        RacePlan::multiplier(m)
    }
}

/// CarloPlanFields: the fields in their C# order, read back as PlanFromFields does.
fn fields(ui: &mut egui::Ui, p: &mut RacePlan) {
    ui.horizontal_wrapped(|ui| {
        ui.spacing_mut().item_spacing = egui::vec2(8., 6.);
        chip(ui, |ui| {
            caption(ui, "x.length");
            let mut minutes = p.length_kind == RaceLength::Minutes;
            let mut length = if minutes { p.minutes } else { p.laps };
            number_box(ui, "length", &mut length, 44.);
            combo(
                ui,
                "kind",
                82.,
                &mut minutes,
                &[(false, L::get("x.laps_2")), (true, L::get("x.minutes"))],
            );
            p.length_kind = if minutes { RaceLength::Minutes } else { RaceLength::Laps };
            p.laps = if minutes { 0 } else { length.max(0) };
            p.minutes = if minutes { length.max(0) } else { 0 };
        });
        for (key, salt, setting) in [
            ("x.fuel_consumption", "fuel", &mut p.fuel_multiplier),
            ("x.tyre_wear", "tyres", &mut p.tyre_wear_multiplier),
        ] {
            chip(ui, |ui| {
                caption(ui, key);
                let mut m = nearest(*setting);
                let before = m;
                let options = MULTIPLIERS.map(|n| (n, multiplier_label(n)));
                egui::ComboBox::from_id_salt(("carlo-plan", salt))
                    .width(62.)
                    .selected_text(style::text(multiplier_label(m), 10., Color32::WHITE))
                    .show_ui(ui, |ui| {
                        for (v, label) in &options {
                            if ui.selectable_label(m == *v, label.as_str()).clicked() {
                                m = *v;
                            }
                        }
                    });
                if m != before {
                    *setting = m;
                }
            });
        }
        chip(ui, |ui| tick(ui, &mut p.refuelling_allowed, "x.refuelling_allowed"));
        chip(ui, |ui| {
            caption(ui, "x.mandatory_stops");
            let mut stops = p.mandatory_stops.clamp(0, 3);
            let before = stops;
            combo(ui, "stops", 46., &mut stops, &[0, 1, 2, 3].map(|n| (n, n.to_string())));
            if stops != before {
                p.mandatory_stops = stops;
            }
            tick(ui, &mut p.mandatory_tyre_change, "x.with_new_tyres");
        });
        chip(ui, |ui| {
            caption(ui, "x.weather");
            combo(
                ui,
                "weather",
                110.,
                &mut p.weather,
                &[
                    (WeatherForecast::Dry, L::get("x.dry")),
                    (WeatherForecast::Wet, L::get("x.wet")),
                    (WeatherForecast::RainExpected, L::get("x.rain_expected")),
                    (WeatherForecast::DryingExpected, L::get("x.drying")),
                ],
            );
            caption(ui, "x.around_lap");
            number_box(ui, "weather-lap", &mut p.weather_change_lap, 34.);
        });
        chip(ui, |ui| {
            caption(ui, "x.reserve");
            // SelectedIndex = ReserveLaps <= 0.5 ? 0 : >= 2 ? 2 : 1
            let mut reserve = if p.reserve_laps <= 0.5 {
                0.5
            } else if p.reserve_laps >= 2. {
                2.
            } else {
                1.
            };
            let before = reserve;
            combo(
                ui,
                "reserve",
                82.,
                &mut reserve,
                &[
                    (0.5, L::get("x.12_lap")),
                    (1., L::get("x.1_lap")),
                    (2., L::get("x.2_laps")),
                ],
            );
            if reserve != before {
                p.reserve_laps = reserve;
            }
        });
        chip(ui, |ui| tick(ui, &mut p.formation_lap, "x.warm_up_lap"));
        chip(ui, |ui| tick(ui, &mut p.extra_lap, "x.extra_lap_after_the_time"));
    });
}

/// Carlo's strategy: the four figures (CarloStrategyKpiGrid) and the summary in the chosen language.
fn strategy_card(ui: &mut egui::Ui, snapshot: Option<&StrategySnapshot>) {
    Card::new().bar(TEAL).show(ui, |ui| {
        style::title(ui, L::get("x.strategy"), TEAL, 8.);
        if let Some(s) = snapshot.filter(|s| s.litres_per_lap > 0. || s.plan.is_set() || s.result.is_some()) {
            let figures = kpis(s);
            let colours = [style::CYAN, TEAL, GOLD, style::CORAL];
            let labels = ["x.fuel_consumption", "x.fuel", "x.tyre_wear", "x.mandatory_stops"];
            ui.columns(4, |columns| {
                for (i, column) in columns.iter_mut().enumerate() {
                    style::tile(
                        column,
                        style::black(0x16),
                        &L::get(labels[i]),
                        8.,
                        RichText::new(&figures[i]).size(15.).monospace().strong().color(colours[i]),
                    );
                }
            });
            ui.add_space(8.);
        }
        let text = snapshot.map_or_else(
            || L::get("x.carlo_calculates_as_soon_as_he_knows_the"),
            |s| summary(s).join("\n"),
        );
        style::wrap(ui, text, 11., style::white(0xD8));
    });
}

/// The four figures as UpdateCarloStrategyUi writes them.
pub(super) fn kpis(s: &StrategySnapshot) -> [String; 4] {
    let fuel = if s.litres_per_lap > 0. {
        format!("{:.2} L", s.litres_per_lap)
    } else {
        "—".into()
    };
    let start = s.result.as_ref().map_or_else(
        || "—".into(),
        |r| {
            if r.pre_race {
                format!("{:.0} L", r.start_fuel)
            } else {
                format!("{:.1} L", s.fuel_now)
            }
        },
    );
    let tyres = if s.tyre_wear_per_lap > 0. {
        format!("{:.1}%", s.tyre_wear_per_lap * 100.)
    } else {
        "—".into()
    };
    let stops = s.result.as_ref().map_or_else(
        || s.plan.mandatory_stops.to_string(),
        |r| {
            if r.stops.is_empty() {
                "0".into()
            } else {
                format!(
                    "{} (L{})",
                    r.stops.len(),
                    r.stops.iter().map(|st| st.lap.to_string()).collect::<Vec<_>>().join(",")
                )
            }
        },
    );
    [fuel, start, tyres, stops]
}

/// The setup advice of the last stint (in the box, or two laps before the tank is empty), with what can be adjusted
/// on this car above it.
fn advice_card(ui: &mut egui::Ui, live: Option<&Live>, car: Option<&CarSetupProfile>) {
    Card::new().bar(GOLD).show(ui, |ui| {
        style::title(ui, L::get("x.setup_advice_last_stint"), GOLD, 6.);
        if let Some(car) = car {
            ui.add(
                egui::Label::new(
                    RichText::new(car_profile(car)).size(10.).monospace().color(style::white(0x90)),
                )
                .wrap(),
            );
            ui.add_space(6.);
        }
        let advice = live.map(|v| v.advice.as_str()).filter(|a| !a.is_empty());
        style::wrap(
            ui,
            advice.map_or_else(|| L::get("x.carlo_gives_setup_advice_when_you_are_in"), str::to_owned),
            11.,
            style::white(0xD8),
        );
    });
}

/// Setup test: did Carlo's change help? The last verdict stays between runs of the app.
fn test_card(ui: &mut egui::Ui, test: Option<&(String, String)>) {
    Card::new().bar(TEAL).show(ui, |ui| {
        style::title(ui, L::get("ui.setup_test.title"), TEAL, 6.);
        match test {
            Some((main, corners)) => {
                style::wrap(ui, main, 11., style::white(0xD8));
                if !corners.is_empty() {
                    ui.add_space(6.);
                    ui.add(
                        egui::Label::new(
                            RichText::new(corners).size(10.).monospace().color(style::white(0x90)),
                        )
                        .wrap(),
                    );
                }
            }
            None => {
                style::wrap(ui, L::get("ui.setup_test.empty"), 11., style::white(0xD8));
            }
        }
    });
}

/// ShowCarloAdvice's text: the changes with their reasons, what he checked and found right, and what he saw without
/// a knob for it on this car.
pub(super) fn advice_text(a: &SetupAdvice, p: &CarloPhrases) -> String {
    let mut sb = String::new();
    if !a.enough {
        sb.push_str(&L::get("ui.carlo.not_enough"));
    } else if a.changes.is_empty() {
        sb.push_str(&L::get(if a.wet { "ui.carlo.all_good_wet" } else { "ui.carlo.all_good" }));
    } else {
        for c in &a.changes {
            let mark = match c.severity {
                s if s >= 3 => "‼",
                2 => "!",
                _ => "•",
            };
            sb.push_str(&format!("{mark} {}", p.describe(c)));
            if !c.verified {
                sb.push_str(&L::get("ui.carlo.verify_car"));
            }
            sb.push('\n');
            sb.push_str(&format!("    {}.\n", p.reason(c)));
        }
    }
    if a.enough && !a.checks.is_empty() {
        sb.push('\n');
        for c in &a.checks {
            sb.push_str(&format!("✓ {}\n", p.check_text(c)));
        }
    }
    if !a.not_adjustable.is_empty() {
        sb.push('\n');
        let names = a.not_adjustable.iter().map(|s| symptom_name(*s)).collect::<Vec<_>>();
        sb.push_str(&L::get_args("ui.carlo.no_knob", &[names.join(", ").into()]));
    }
    sb.trim_end().to_owned()
}

/// DescribeCarProfile: "Adjustable (AMS2 class GT3, estimated per class): camber, springs, …".
pub(super) fn car_profile(car: &CarSetupProfile) -> String {
    let source = if car.source_key.is_empty() {
        car.source.clone()
    } else {
        let args = car.source_args.iter().map(FmtArg::from).collect::<Vec<_>>();
        L::get_args(&car.source_key, &args)
    };
    let estimated = if car.verified { String::new() } else { L::get("ui.carlo.estimated_per_class") };
    let params = car.adjustable.iter().map(|p| param_name(*p)).collect::<Vec<_>>();
    L::get_args(
        "ui.carlo.adjustable",
        &[source.into(), estimated.into(), params.join(", ").into()],
    )
}

fn param_name(p: SetupParam) -> String {
    match p {
        SetupParam::TractionControl => "TC".into(),
        SetupParam::Abs => "ABS".into(),
        _ => {
            let key = setup_options::default_label(p);
            let text = L::get(&key);
            if text == key {
                p.name().to_string()
            } else {
                text
            }
        }
    }
}

fn symptom_name(s: Symptom) -> String {
    let key = match s {
        Symptom::FrontLocking => "ui.setup.symptom.front_locking",
        Symptom::RearLocking => "ui.setup.symptom.rear_locking",
        Symptom::ExitWheelspin => "ui.setup.symptom.exit_wheelspin",
        Symptom::EntryOversteer => "ui.setup.symptom.entry_oversteer",
        Symptom::MidOversteer => "ui.setup.symptom.mid_oversteer",
        Symptom::ExitOversteer => "ui.setup.symptom.exit_oversteer",
        Symptom::Understeer => "ui.setup.symptom.understeer",
        Symptom::Bottoming => "ui.setup.symptom.bottoming",
        Symptom::OnLimiter => "ui.setup.symptom.on_limiter",
        Symptom::TopGearUnused | Symptom::TopGearLong => "ui.setup.symptom.top_gear",
        _ => return s.name().to_string(),
    };
    L::get(key)
}

/// CarloSummary: the plan, the fuel, the lap time, the tyres, the stops and the pit loss, one line each.
pub(super) fn summary(s: &StrategySnapshot) -> Vec<String> {
    const CHAMP: &str = "kampioenschap ronde ";
    let plan = &s.plan;
    let source = if plan.source == "handmatig" {
        L::get("ui.carlo.src.manual")
    } else if let Some(round) = plan.source.strip_prefix(CHAMP) {
        L::get_args("ui.carlo.src.champ_round", &[round.into()])
    } else {
        plan.source.clone()
    };
    let mut first = L::get_args("ui.carlo.sum.plan", &[describe_plan(plan).into()]);
    if plan.is_set() && !source.is_empty() {
        first.push_str(&format!(" ({source})"));
    }
    let fuel_source = match s.fuel_source_kind {
        FuelSourceKind::Off => L::get("ui.carlo.src.fuel_off"),
        FuelSourceKind::Measured => L::get("ui.carlo.src.measured"),
        FuelSourceKind::History if !s.history_source.is_empty() => s.history_source.clone(),
        FuelSourceKind::History => L::get("ui.carlo.src.this_weekend"),
        _ => L::get("ui.carlo.src.not_measured"),
    };
    let mut lines = vec![
        first,
        if s.litres_per_lap > 0. {
            L::get_args("ui.carlo.sum.fuel", &[s.litres_per_lap.into(), fuel_source.into()])
        } else {
            L::get_args("ui.carlo.sum.fuel_none", &[fuel_source.into()])
        },
    ];
    if s.avg_lap_time > 0. {
        lines.push(L::get_args("ui.carlo.sum.avg_lap", &[lap_time_text(s.avg_lap_time).into()]));
    }
    if s.tyre_wear_per_lap > 0. {
        lines.push(L::get_args("ui.carlo.sum.tyres", &[(s.tyre_wear_per_lap * 100.).into()]));
    }
    if let Some(r) = &s.result {
        lines.push(if r.pre_race {
            L::get_args("ui.carlo.sum.race", &[s.total_laps.into(), r.start_fuel.into()])
        } else {
            L::get_args(
                "ui.carlo.sum.now",
                &[s.fuel_now.into(), s.now_lap.into(), s.total_laps.into()],
            )
        });
        if r.fuel_save_per_lap > 0. {
            lines.push(L::get_args(
                "ui.carlo.sum.short",
                &[r.litres_short_without_stop.into(), r.fuel_save_per_lap.into()],
            ));
        } else if r.stops.is_empty() {
            lines.push(L::get_args("ui.carlo.sum.no_stop", &[r.margin_at_flag.max(0.).into()]));
        }
        for stop in &r.stops {
            lines.push(L::get_args(
                "ui.carlo.sum.stop",
                &[stop.lap.into(), describe_stop(stop).into()],
            ));
        }
    }
    if s.pit_loss > 0. {
        lines.push(L::get_args("ui.carlo.sum.pit_loss", &[s.pit_loss.into()]));
    }
    lines
}

/// "25 laps, fuel use 2x, 1 mandatory stop(s), dry" in the chosen language (DescribePlan).
pub(super) fn describe_plan(p: &RacePlan) -> String {
    if !p.is_set() {
        return L::get("ui.carlo.plan.not_set");
    }
    let mut parts = vec![if p.length_kind == RaceLength::Laps {
        L::get_args("ui.carlo.plan.laps", &[p.laps.into()])
    } else {
        L::get_args(
            if p.extra_lap { "ui.carlo.plan.extra_lap" } else { "ui.carlo.plan.minutes" },
            &[p.minutes.into()],
        )
    }];
    if p.fuel_multiplier != 1. {
        parts.push(if p.fuel_multiplier == 0. {
            L::get("ui.carlo.plan.fuel_off")
        } else {
            L::get_args("ui.carlo.plan.fuel", &[RacePlan::multiplier(p.fuel_multiplier).into()])
        });
    }
    if p.tyre_wear_multiplier != 1. {
        parts.push(if p.tyre_wear_multiplier == 0. {
            L::get("ui.carlo.plan.tyres_off")
        } else {
            L::get_args(
                "ui.carlo.plan.tyres",
                &[RacePlan::multiplier(p.tyre_wear_multiplier).into()],
            )
        });
    }
    if !p.refuelling_allowed {
        parts.push(L::get("ui.carlo.plan.no_refuel"));
    }
    if p.mandatory_stops > 0 {
        parts.push(L::get_args(
            if p.mandatory_tyre_change { "ui.carlo.plan.stops_tyres" } else { "ui.carlo.plan.stops" },
            &[p.mandatory_stops.into()],
        ));
    }
    if p.formation_lap {
        parts.push(L::get("ui.carlo.plan.formation"));
    }
    parts.push(match p.weather {
        WeatherForecast::Wet => L::get("ui.carlo.plan.wet"),
        WeatherForecast::RainExpected if p.weather_change_lap > 0 => {
            L::get_args("ui.carlo.plan.rain_at", &[p.weather_change_lap.into()])
        }
        WeatherForecast::RainExpected => L::get("ui.carlo.plan.rain"),
        WeatherForecast::DryingExpected if p.weather_change_lap > 0 => {
            L::get_args("ui.carlo.plan.drying_at", &[p.weather_change_lap.into()])
        }
        WeatherForecast::DryingExpected => L::get("ui.carlo.plan.drying"),
        _ => L::get("ui.carlo.plan.dry"),
    });
    parts.join(", ")
}

fn describe_stop(stop: &PlannedStop) -> String {
    let mut parts = Vec::new();
    if stop.fuel_to_add > 0. {
        parts.push(L::get_args("ui.carlo.stop.fuel", &[stop.fuel_to_add.into()]));
    }
    if stop.change_tyres {
        parts.push(L::get(match stop.compound {
            CompoundKind::Soft => "ui.carlo.stop.soft",
            CompoundKind::Medium => "ui.carlo.stop.medium",
            CompoundKind::Hard => "ui.carlo.stop.hard",
            CompoundKind::Inter => "ui.carlo.stop.inter",
            CompoundKind::Wet => "ui.carlo.stop.wet",
            _ => "ui.carlo.stop.fresh",
        }));
    }
    if parts.is_empty() {
        parts.push(L::get("ui.carlo.stop.mandatory_only"));
    }
    parts.join(" + ")
}

/// LapTimeText: "1:42.3" (minutes, seconds, tenths cut off).
pub(super) fn lap_time_text(seconds: f32) -> String {
    let ms = (f64::from(seconds) * 1000.).max(0.) as i64;
    format!("{}:{:02}.{}", ms / 60_000, (ms / 1000) % 60, (ms % 1000) / 100)
}

/// The session's setup panels below Carlo's summary, as ShowLocalSetupAdvice fills them: "Start here: top
/// priorities", "Diagnosis — adjustment" (the red and yellow findings, red first) and "Details per category".
pub(crate) fn session_advice(
    ui: &mut egui::Ui,
    advice: &pitcrew_services::analysis::local_setup_advisor::SetupAdviceResult,
) {
    use pitcrew_services::analysis::setup_value_display;
    if !advice.priority_recommendations.is_empty() {
        Card::new()
            .fill(style::alpha(RED, 0x14))
            .outline(style::alpha(RED, 0x40))
            .show(ui, |ui| {
                style::title(ui, L::get("x.start_here_top_priorities"), style::PINK, 8.);
                for (i, r) in advice.priority_recommendations.iter().enumerate() {
                    egui::Frame::new()
                        .fill(style::black(0x18))
                        .corner_radius(5)
                        .inner_margin(egui::Margin::symmetric(8, 5))
                        .show(ui, |ui| {
                            ui.set_min_width(ui.available_width());
                            ui.horizontal(|ui| {
                                egui::Frame::new()
                                    .fill(style::alpha(RED, 0x35))
                                    .corner_radius(4)
                                    .inner_margin(egui::Margin::symmetric(6, 1))
                                    .show(ui, |ui| {
                                        ui.label(
                                            RichText::new(format!("{}.", i + 1))
                                                .size(10.)
                                                .monospace()
                                                .strong()
                                                .color(Color32::from_rgb(0xFF, 0x85, 0x8F)),
                                        );
                                    });
                                ui.add(
                                    egui::Label::new(
                                        style::text(&r.text, 11., style::severity(&r.severity)).strong(),
                                    )
                                    .wrap(),
                                );
                            });
                        });
                    ui.add_space(4.);
                }
            });
    }
    let mut problems = advice
        .categories
        .iter()
        .flat_map(|c| c.recommendations.iter().map(move |r| (c, r)))
        .filter(|(_, r)| r.severity == "red" || r.severity == "yellow")
        .collect::<Vec<_>>();
    problems.sort_by_key(|(_, r)| if r.severity == "red" { 0 } else { 1 });
    if !problems.is_empty() {
        style::title(ui, L::get("x.diagnosis_adjustment"), GOLD, 6.);
        for (c, r) in problems {
            let colour = style::severity(&r.severity);
            Card::new()
                .fill(style::white(0x14))
                .bar(colour)
                .padding(12, 9)
                .below(6.)
                .show(ui, |ui| {
                    ui.horizontal(|ui| {
                        ui.label(style::text(if r.severity == "red" { "🔴" } else { "🟡" }, 11., colour));
                        ui.add(egui::Label::new(style::text(&r.text, 11., Color32::WHITE).strong()).wrap());
                    });
                    ui.horizontal(|ui| {
                        ui.add_space(20.);
                        style::wrap(ui, &r.detail, 10., style::white(0xB8));
                    });
                    ui.horizontal(|ui| {
                        ui.add_space(20.);
                        egui::Frame::new()
                            .fill(style::alpha(TEAL, 0x1A))
                            .corner_radius(4)
                            .inner_margin(egui::Margin::symmetric(8, 3))
                            .show(ui, |ui| {
                                ui.label(RichText::new(&c.category).size(9.).monospace().strong().color(TEAL));
                            });
                    });
                });
        }
        ui.add_space(6.);
    }
    if !advice.categories.is_empty() {
        style::title(ui, L::get("x.details_per_category"), GOLD, 6.);
        for c in &advice.categories {
            let colour = style::severity(&c.status);
            Card::new()
                .fill(style::white(0x14))
                .bar(colour)
                .padding(12, 10)
                .below(8.)
                .show(ui, |ui| {
                    ui.horizontal(|ui| {
                        let (dot, _) = ui.allocate_exact_size(egui::vec2(8., 8.), egui::Sense::hover());
                        ui.painter().circle_filled(dot.center(), 4., colour);
                        ui.label(style::text(&c.category, 11., Color32::WHITE).strong());
                        let values = c
                            .current_values
                            .iter()
                            .map(|(name, v)| setup_value_display::format(name, &v.to_json()))
                            .collect::<Vec<_>>()
                            .join(" | ");
                        if !values.is_empty() {
                            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                                egui::Frame::new()
                                    .fill(style::black(0x16))
                                    .corner_radius(4)
                                    .inner_margin(egui::Margin::symmetric(7, 2))
                                    .show(ui, |ui| {
                                        ui.add(
                                            egui::Label::new(
                                                RichText::new(values).size(9.).monospace().color(style::white(0xA0)),
                                            )
                                            .wrap(),
                                        );
                                    });
                            });
                        }
                    });
                    ui.add_space(6.);
                    for r in &c.recommendations {
                        let colour = style::severity(&r.severity);
                        egui::Frame::new().inner_margin(egui::Margin{left:8,..Default::default()}).show(ui, |ui| {
                            Card::new()
                                .fill(style::black(0x12))
                                .bar(colour)
                                .bar_width(2.)
                                .radius(4)
                                .padding(8, 5)
                                .below(3.)
                                .show(ui, |ui| {
                                    ui.add(egui::Label::new(style::text(&r.text, 10., colour).strong()).wrap());
                                    if !r.detail.is_empty() {
                                        style::wrap(ui, &r.detail, 9., style::white(0xB0));
                                    }
                                });
                        });
                    }
                });
        }
    }
}

#[cfg(test)]
mod view_tests {
    use super::*;
    use pitcrew_core::strategy::StrategyResult;

    #[test]
    fn strategy_figures_read_as_the_csharp_tiles() {
        let mut s = StrategySnapshot::default();
        assert_eq!(kpis(&s), ["—", "—", "—", "0"].map(String::from));
        s.litres_per_lap = 2.456;
        s.tyre_wear_per_lap = 0.0123;
        s.fuel_now = 41.27;
        s.result = Some(StrategyResult {
            pre_race: false,
            total_laps: 30.,
            laps_to_go: 20.,
            litres_per_lap: 2.456,
            litres_to_finish: 50.,
            start_fuel: 80.,
            stops: vec![
                PlannedStop { lap: 12, ..Default::default() },
                PlannedStop { lap: 24, ..Default::default() },
            ],
            fuel_save_per_lap: 0.,
            margin_at_flag: 1.,
            litres_short_without_stop: 0.,
            tyre_wear_at_flag: f32::NAN,
        });
        assert_eq!(kpis(&s), ["2.46 L", "41.3 L", "1.2%", "2 (L12,24)"].map(String::from));
    }

    #[test]
    fn lap_time_text_cuts_to_tenths() {
        assert_eq!(lap_time_text(102.37), "1:42.3");
        assert_eq!(lap_time_text(59.99), "0:59.9");
    }

    #[test]
    fn unset_plan_is_described_as_not_set() {
        assert_eq!(describe_plan(&RacePlan::default()), L::get("ui.carlo.plan.not_set"));
        let plan = RacePlan { laps: 20, mandatory_stops: 1, ..Default::default() };
        let text = describe_plan(&plan);
        assert!(text.starts_with(&L::get_args("ui.carlo.plan.laps", &[20.into()])), "{text}");
    }

    #[test]
    fn nearest_multiplier_is_picked_as_select_multiplier() {
        assert_eq!(nearest(1.9), 2.);
        assert_eq!(nearest(0.3), 0.5);
        assert_eq!(nearest(12.), 7.);
    }
}

#[test]
fn race_plan_controls_wrap_at_the_dashboard_edge() {
    crate::resources::initialize_tool_language("en");
    let mut plan = RacePlan::default();
    for width in [540., 980., 1120.] {
        let ctx = egui::Context::default();
        let mut used = egui::Vec2::ZERO;
        let _ = ctx.run(egui::RawInput {
            screen_rect: Some(egui::Rect::from_min_size(egui::Pos2::ZERO, egui::vec2(width, 480.))),
            ..Default::default()
        }, |ctx| {
            egui::CentralPanel::default().show(ctx, |ui| {
                used = ui.scope(|ui| fields(ui, &mut plan)).response.rect.size();
            });
        });
        assert!(used.x <= width && used.y > 45., "{width}: {used:?}");
    }
}
