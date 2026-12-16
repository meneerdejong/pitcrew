//! Port of `LocalSetupAdvisor.cs`: setup problems diagnosed from what the telemetry shows, using Carlo's 7-step
//! system. Six categories and, when the community's setups are known, a comparison with them.

use super::local_benchmark_engine::CommunitySetupBenchmark;
use super::post_session_analyzer::SessionAnalysis;
use super::stand_ins::Texts;
use super::text::{args, dotnet_sort, fixed, float_text, max, min, round_digits, signed_one_decimal, Lines};
use pitcrew_core::championship::dotnet::contains_ignore_case;

/// A value of a category's `CurrentValues` (a C# `object`: a `float` or an `int`).
#[derive(Debug, Clone, Copy, PartialEq)]
pub enum SetupValue {
    Float(f32),
    Int(i32),
}

impl SetupValue {
    /// The value as `JsonSerializer.SerializeToElement` makes it: a whole number, or the float by its shortest
    /// digits (1.7f is 1.7, not 1.7000000476837158), for [`SetupValueDisplay`](super::setup_value_display).
    pub fn to_json(&self) -> serde_json::Value {
        match self {
            SetupValue::Int(n) => serde_json::Value::from(*n),
            SetupValue::Float(v) => {
                float_text(*v).parse::<f64>().ok().and_then(serde_json::Number::from_f64).map_or(serde_json::Value::Null, serde_json::Value::Number)
            }
        }
    }
}

fn rec(severity: &str, text: String, detail: String, adjustments: Option<Vec<SetupAdjustment>>) -> SetupRecommendation {
    SetupRecommendation { severity: severity.to_string(), text, detail, category: None, adjustments }
}

fn adj(setting: &str, direction: &str, label: String) -> SetupAdjustment {
    SetupAdjustment { setting: setting.to_string(), direction: direction.to_string(), label }
}

/// Local setup advisor. Diagnoses setup problems from telemetry symptoms.
pub struct LocalSetupAdvisor<'a> {
    texts: &'a dyn Texts,
}

impl<'a> LocalSetupAdvisor<'a> {
    pub fn new(texts: &'a dyn Texts) -> Self {
        LocalSetupAdvisor { texts }
    }

    /// Run all diagnostic checks and return structured advice.
    pub fn diagnose(&self, analysis: &SessionAnalysis, community_setup: Option<&CommunitySetupBenchmark>) -> SetupAdviceResult {
        let mut categories = vec![
            self.diagnose_aero(analysis),
            self.diagnose_tyres(analysis),
            self.diagnose_brakes(analysis),
            self.diagnose_suspension(analysis),
            self.diagnose_electronics(analysis),
            self.diagnose_fuel_strategy(analysis),
        ];

        // Community setup comparison (optional)
        if let Some(community) = self.diagnose_community_setup(analysis, community_setup) {
            categories.push(community);
        }

        // Collect and sort all recommendations by severity
        let mut all_recs: Vec<SetupRecommendation> = Vec::new();
        for cat in &mut categories {
            for rec in &mut cat.recommendations {
                rec.category = Some(cat.category.clone());
                all_recs.push(rec.clone());
            }
        }
        dotnet_sort(&mut all_recs, &|a, b| severity_order(&a.severity).cmp(&severity_order(&b.severity)));

        SetupAdviceResult {
            narrative: self.build_narrative(&all_recs, analysis),
            priority_recommendations: all_recs.into_iter().take(5).collect(),
            categories,
            track: analysis.track.clone(),
            car: analysis.car.clone(),
            is_wet: analysis.rain_density > 0.1,
        }
    }

    // ── Aerodynamics ────────────────────────────────────────────────────────

    fn diagnose_aero(&self, a: &SessionAnalysis) -> SetupCategory {
        let l = self.texts;
        let mut recs = Vec::new();
        let mut current: Vec<(String, SetupValue)> = Vec::new();

        let wing_front = a.setup_wing_front;
        let wing_rear = a.setup_wing_rear;
        let (rh_fl, rh_fr) = (a.setup_ride_height_fl, a.setup_ride_height_fr);
        let (rh_rl, rh_rr) = (a.setup_ride_height_rl, a.setup_ride_height_rr);

        let front_rh = (rh_fl + rh_fr) / 2.0;
        let rear_rh = (rh_rl + rh_rr) / 2.0;
        let rake_mm = (rear_rh - front_rh) * 10.0; // the setup's ride heights are in cm (AMS2; the LMU reader converts to cm)

        if wing_front > 0.0 || wing_rear > 0.0 {
            current.push(("wing_front".to_string(), SetupValue::Float(wing_front)));
            current.push(("wing_rear".to_string(), SetupValue::Float(wing_rear)));
        }
        if front_rh > 0.0 || rear_rh > 0.0 {
            current.push(("front_ride_height_mm".to_string(), SetupValue::Float(round_digits(front_rh * 10.0, 1))));
            current.push(("rear_ride_height_mm".to_string(), SetupValue::Float(round_digits(rear_rh * 10.0, 1))));
            current.push(("rake_mm".to_string(), SetupValue::Float(round_digits(rake_mm, 1))));
        }

        // Rake analysis
        if front_rh > 0.0 && rear_rh > 0.0 {
            if rake_mm < 0.0 {
                recs.push(rec(
                    "red",
                    l.get("setup.aero.negative_rake"),
                    l.format("setup.aero.negative_rake_detail", args![fixed(rear_rh * 10.0, 1), fixed(front_rh * 10.0, 1)]),
                    Some(vec![adj("ride_height_rear", "up", l.get("setup.aero.rear_ride_height_up"))]),
                ));
            } else if rake_mm < 1.0 && wing_rear > 0.0 {
                recs.push(rec(
                    "yellow",
                    l.get("setup.aero.rake_low"),
                    l.format("setup.aero.rake_low_detail", args![fixed(rake_mm, 1)]),
                    Some(vec![adj("ride_height_rear", "up", l.get("setup.aero.rear_ride_height_up"))]),
                ));
            }
        }

        // Wing analysis based on speed
        let max_spd = a.driving_metrics.as_ref().map_or(0.0, |d| d.max_speed);
        let avg_spd = a.driving_metrics.as_ref().map_or(0.0, |d| d.avg_speed);
        // (PostSessionAnalyzer gives km/h since 17 Oct 2026; this converted from m/s here)

        if wing_rear > 0.0 && max_spd > 0.0 {
            if max_spd < 200.0 && avg_spd > 120.0 {
                recs.push(rec(
                    "green",
                    l.get("setup.aero.wing_appropriate"),
                    l.format("setup.aero.wing_appropriate_detail", args![fixed(max_spd, 0)]),
                    None,
                ));
            } else if max_spd > 280.0 && wing_rear > 15.0 {
                recs.push(rec(
                    "yellow",
                    l.get("setup.aero.consider_lower_rear_wing"),
                    l.format("setup.aero.consider_lower_rear_wing_detail", args![fixed(max_spd, 0), float_text(wing_rear)]),
                    Some(vec![
                        adj("wing_rear", "down", l.get("setup.aero.rear_wing_down")),
                        adj("ride_height_rear", "down", l.get("setup.aero.rear_ride_height_down")),
                    ]),
                ));
            }
        }

        if recs.is_empty() {
            recs.push(rec("green", l.get("setup.aero.data_limited"), l.get("setup.aero.data_limited_detail"), None));
        }

        SetupCategory::new(l.get("setup.category.aerodynamics"), recs, current)
    }

    // ── Tyres ───────────────────────────────────────────────────────────────

    fn diagnose_tyres(&self, a: &SessionAnalysis) -> SetupCategory {
        let l = self.texts;
        let mut recs = Vec::new();

        // Get tyre temps from surface analysis
        if let Some(wheels) = a.tyre_surface_analysis.as_ref().map(|t| &t.wheels).filter(|w| w.len() >= 4) {
            let (fl, fr) = (wheels[0].overall_temp, wheels[1].overall_temp);
            let (rl, rr) = (wheels[2].overall_temp, wheels[3].overall_temp);
            let (front_avg, rear_avg) = ((fl + fr) / 2.0, (rl + rr) / 2.0);
            let (left_avg, right_avg) = ((fl + rl) / 2.0, (fr + rr) / 2.0);

            // Front-rear balance → understeer/oversteer
            let fr_delta = front_avg - rear_avg;
            if front_avg > 0.0 && rear_avg > 0.0 {
                if fr_delta > 12.0 {
                    recs.push(rec(
                        "red",
                        l.format("setup.tyres.understeer_severe", args![fixed(fr_delta, 0)]),
                        l.get("setup.tyres.understeer_severe_detail"),
                        Some(vec![
                            adj("wing_front", "down", l.get("setup.tyres.front_wing_down")),
                            adj("arb_front", "down", l.get("setup.tyres.front_arb_down")),
                            adj("brake_bias", "down", l.get("setup.tyres.brake_bias_down")),
                        ]),
                    ));
                } else if fr_delta > 8.0 {
                    recs.push(rec(
                        "yellow",
                        l.format("setup.tyres.understeer_mild", args![fixed(fr_delta, 0)]),
                        l.get("setup.tyres.understeer_mild_detail"),
                        Some(vec![
                            adj("wing_front", "down", l.get("setup.tyres.front_wing_down")),
                            adj("ride_height_rear", "up", l.get("setup.aero.rear_ride_height_up")),
                        ]),
                    ));
                } else if fr_delta < -12.0 {
                    recs.push(rec(
                        "red",
                        l.format("setup.tyres.oversteer_severe", args![fixed(fr_delta.abs(), 0)]),
                        l.get("setup.tyres.oversteer_severe_detail"),
                        Some(vec![
                            adj("wing_rear", "up", l.get("setup.tyres.rear_wing_up")),
                            adj("arb_rear", "down", l.get("setup.tyres.rear_arb_down")),
                            adj("traction_control", "up", l.get("setup.tyres.traction_control_up")),
                        ]),
                    ));
                } else if fr_delta < -8.0 {
                    recs.push(rec(
                        "yellow",
                        l.format("setup.tyres.oversteer_mild", args![fixed(fr_delta.abs(), 0)]),
                        l.get("setup.tyres.oversteer_mild_detail"),
                        Some(vec![
                            adj("wing_rear", "up", l.get("setup.tyres.rear_wing_up")),
                            adj("arb_rear", "down", l.get("setup.tyres.rear_arb_down")),
                        ]),
                    ));
                }
            }

            // Left-right asymmetry
            let lr_delta = (left_avg - right_avg).abs();
            if left_avg > 0.0 && right_avg > 0.0 && lr_delta > 10.0 {
                let warmer_side = l.get(if left_avg > right_avg { "setup.tyres.side_left" } else { "setup.tyres.side_right" });
                recs.push(rec(
                    "yellow",
                    l.format("setup.tyres.temp_asymmetry", args![warmer_side, fixed(lr_delta, 0)]),
                    l.get("setup.tyres.temp_asymmetry_detail"),
                    None,
                ));
            }

            // Absolute temperature warnings
            let max_temp = max(max(fl, fr), max(rl, rr));
            if max_temp > 125.0 {
                recs.push(rec(
                    "red",
                    l.format("setup.tyres.overheated", args![fixed(max_temp, 0)]),
                    l.get("setup.tyres.overheated_detail"),
                    Some(vec![
                        adj("spring_front", "down", l.get("setup.tyres.springs_down")),
                        adj("tyre_pressure", "down", l.get("setup.tyres.pressure_down")),
                    ]),
                ));
            } else if max_temp < 70.0 && max_temp > 0.0 {
                recs.push(rec(
                    "yellow",
                    l.format("setup.tyres.too_cold", args![fixed(max_temp, 0)]),
                    l.get("setup.tyres.too_cold_detail"),
                    Some(vec![adj("tyre_pressure", "up", l.get("setup.tyres.pressure_up"))]),
                ));
            }
        }

        // Wear analysis from degradation data
        if let Some(deg) = &a.tyre_degradation {
            let max_wear = max(max(deg.total_wear_fl, deg.total_wear_fr), max(deg.total_wear_rl, deg.total_wear_rr));

            if max_wear > 80.0 {
                recs.push(rec(
                    "red",
                    l.format("setup.tyres.heavy_wear", args![fixed(max_wear, 0)]),
                    l.get("setup.tyres.heavy_wear_detail"),
                    None,
                ));
            } else if max_wear > 60.0 {
                recs.push(rec(
                    "yellow",
                    l.format("setup.tyres.wear_approaching_cliff", args![fixed(max_wear, 0)]),
                    l.get("setup.tyres.wear_approaching_cliff_detail"),
                    None,
                ));
            }

            // Front-rear wear imbalance
            let front_wear = (deg.total_wear_fl + deg.total_wear_fr) / 2.0;
            let rear_wear = (deg.total_wear_rl + deg.total_wear_rr) / 2.0;
            if (front_wear - rear_wear).abs() > 15.0 {
                let faster = l.get(if front_wear > rear_wear { "setup.tyres.front_tyres" } else { "setup.tyres.rear_tyres" });
                recs.push(rec(
                    "yellow",
                    l.format("setup.tyres.wearing_faster", args![faster]),
                    l.get("setup.tyres.wearing_faster_detail"),
                    None,
                ));
            }
        }

        // (The C# fills a table of the four temperatures here and then does not hand it over: no current values)
        SetupCategory::new(l.get("setup.category.tyres"), recs, Vec::new())
    }

    // ── Brakes ──────────────────────────────────────────────────────────────

    fn diagnose_brakes(&self, a: &SessionAnalysis) -> SetupCategory {
        let l = self.texts;
        let mut recs = Vec::new();

        let Some(bt) = a.brake_temperatures.as_ref().filter(|bt| !(bt.avg_fl == 0.0 && bt.avg_fr == 0.0)) else {
            recs.push(rec("green", l.get("setup.brakes.no_data"), l.get("setup.brakes.no_data_detail"), None));
            return SetupCategory::new(l.get("setup.category.brakes"), recs, Vec::new());
        };

        let front_avg = (bt.avg_fl + bt.avg_fr) / 2.0;
        let rear_avg = (bt.avg_rl + bt.avg_rr) / 2.0;
        let overall_avg = (front_avg + rear_avg) / 2.0;
        let max_temp = max(max(bt.max_fl, bt.max_fr), max(bt.max_rl, bt.max_rr));

        let current = vec![
            ("avg_front".to_string(), SetupValue::Float(front_avg)),
            ("avg_rear".to_string(), SetupValue::Float(rear_avg)),
            ("max_temp".to_string(), SetupValue::Float(max_temp)),
        ];

        // Average temp analysis (matches server thresholds)
        if overall_avg > 650.0 {
            recs.push(rec(
                "red",
                l.format("setup.brakes.overheated", args![fixed(overall_avg, 0)]),
                l.get("setup.brakes.overheated_detail"),
                Some(vec![adj("brake_duct", "up", l.get("setup.brakes.brake_cooling_up"))]),
            ));
        } else if overall_avg > 500.0 {
            recs.push(rec(
                "yellow",
                l.format("setup.brakes.temp_high", args![fixed(overall_avg, 0)]),
                l.get("setup.brakes.temp_high_detail"),
                None,
            ));
        } else if overall_avg < 200.0 && overall_avg > 0.0 {
            recs.push(rec(
                "yellow",
                l.format("setup.brakes.too_cold", args![fixed(overall_avg, 0)]),
                l.get("setup.brakes.too_cold_detail"),
                None,
            ));
        }

        // Front-rear imbalance → brake bias issue
        if rear_avg > front_avg + 100.0 {
            recs.push(rec(
                "yellow",
                l.format("setup.brakes.rear_overheated", args![fixed(rear_avg - front_avg, 0)]),
                l.format("setup.brakes.rear_overheated_detail", args![fixed(a.setup_brake_bias, 1)]),
                Some(vec![adj("brake_bias", "up", l.get("setup.brakes.brake_bias_up"))]),
            ));
        }

        if recs.is_empty() {
            recs.push(rec(
                "green",
                l.get("setup.brakes.well_balanced"),
                l.format("setup.brakes.well_balanced_detail", args![fixed(overall_avg, 0)]),
                None,
            ));
        }

        SetupCategory::new(l.get("setup.category.brakes"), recs, current)
    }

    // ── Suspension ──────────────────────────────────────────────────────────

    fn diagnose_suspension(&self, a: &SessionAnalysis) -> SetupCategory {
        let l = self.texts;
        let mut recs = Vec::new();

        let Some(rh) = &a.ride_height_analysis else {
            recs.push(rec("green", l.get("setup.suspension.no_data"), l.get("setup.suspension.no_data_detail"), None));
            return SetupCategory::new(l.get("setup.category.suspension"), recs, Vec::new());
        };

        // Bottoming risk
        let min_rh = min(min(rh.min_fl_mm, rh.min_fr_mm), min(rh.min_rl_mm, rh.min_rr_mm));
        if min_rh < 20.0 && min_rh > 0.0 {
            recs.push(rec(
                "yellow",
                l.format("setup.suspension.bottoming_risk", args![fixed(min_rh, 0)]),
                l.get("setup.suspension.bottoming_risk_detail"),
                Some(vec![
                    adj("ride_height_front", "up", l.get("setup.suspension.ride_height_front_up")),
                    adj("ride_height_rear", "up", l.get("setup.suspension.ride_height_rear_up")),
                ]),
            ));
        }

        if rh.bottoming_pct > 5.0 {
            recs.push(rec(
                "red",
                l.format("setup.suspension.frequent_bottoming", args![fixed(rh.bottoming_pct, 1)]),
                l.get("setup.suspension.frequent_bottoming_detail"),
                None,
            ));
        }

        // Symptom-based from tyre temps
        if let Some(wheels) = a.tyre_surface_analysis.as_ref().map(|t| &t.wheels).filter(|w| w.len() >= 4) {
            let front_t = (wheels[0].overall_temp + wheels[1].overall_temp) / 2.0;
            let rear_t = (wheels[2].overall_temp + wheels[3].overall_temp) / 2.0;

            if front_t > rear_t + 10.0 && front_t > 100.0 {
                recs.push(rec(
                    "yellow",
                    l.get("setup.suspension.stiff_front_suspected"),
                    l.get("setup.suspension.stiff_front_suspected_detail"),
                    Some(vec![
                        adj("spring_front", "down", l.get("setup.suspension.front_springs_down")),
                        adj("arb_front", "down", l.get("setup.suspension.front_arb_down")),
                    ]),
                ));
            } else if rear_t > front_t + 10.0 && rear_t > 100.0 {
                recs.push(rec(
                    "yellow",
                    l.get("setup.suspension.stiff_rear_suspected"),
                    l.get("setup.suspension.stiff_rear_suspected_detail"),
                    Some(vec![
                        adj("spring_rear", "down", l.get("setup.suspension.rear_springs_down")),
                        adj("arb_rear", "down", l.get("setup.tyres.rear_arb_down")),
                    ]),
                ));
            }
        }

        if recs.is_empty() {
            recs.push(rec(
                "green",
                l.get("setup.suspension.suspension_ok"),
                l.get("setup.suspension.suspension_ok_detail"),
                None,
            ));
        }

        SetupCategory::new(l.get("setup.category.suspension"), recs, Vec::new())
    }

    // ── Electronics ─────────────────────────────────────────────────────────

    fn diagnose_electronics(&self, a: &SessionAnalysis) -> SetupCategory {
        let l = self.texts;
        let mut recs = Vec::new();
        let tc = a.setup_traction_control;
        let abs = a.setup_anti_lock;
        let is_wet = a.rain_density > 0.1;

        let current = vec![
            ("traction_control".to_string(), SetupValue::Int(tc)),
            ("anti_lock".to_string(), SetupValue::Int(abs)),
        ];

        if is_wet {
            if tc < 5 && tc > 0 {
                recs.push(rec(
                    "red",
                    l.format("setup.electronics.tc_low_wet", args![tc.to_string()]),
                    l.get("setup.electronics.tc_low_wet_detail"),
                    Some(vec![adj("traction_control", "up", l.get("setup.electronics.tc_up_wet"))]),
                ));
            }

            recs.push(rec(
                "green",
                l.get("setup.electronics.wet_detected"),
                l.get("setup.electronics.wet_detected_detail"),
                None,
            ));
        } else {
            // Dry conditions
            let off_track = a.safety_metrics.as_ref().map_or(0.0, |s| s.off_track_pct);
            let crashes = a.safety_metrics.as_ref().map_or(0, |s| s.crash_count);

            if tc <= 3 && tc > 0 && (off_track > 5.0 || crashes > 2) {
                recs.push(rec(
                    "yellow",
                    l.format("setup.electronics.tc_possibly_low", args![tc.to_string()]),
                    l.get("setup.electronics.tc_possibly_low_detail"),
                    Some(vec![adj("traction_control", "up", l.get("setup.tyres.traction_control_up"))]),
                ));
            } else if tc >= 8 && crashes == 0 && off_track < 2.0 {
                recs.push(rec(
                    "green",
                    l.format("setup.electronics.tc_can_lower", args![tc.to_string()]),
                    l.get("setup.electronics.tc_can_lower_detail"),
                    Some(vec![adj("traction_control", "down", l.get("setup.electronics.tc_down"))]),
                ));
            }
        }

        if recs.is_empty() {
            recs.push(rec(
                "green",
                l.get("setup.electronics.settings_appropriate"),
                l.get("setup.electronics.settings_appropriate_detail"),
                None,
            ));
        }

        SetupCategory::new(l.get("setup.category.electronics"), recs, current)
    }

    // ── Fuel Strategy ───────────────────────────────────────────────────────

    fn diagnose_fuel_strategy(&self, a: &SessionAnalysis) -> SetupCategory {
        let l = self.texts;
        let mut recs = Vec::new();

        let Some(fuel) = a.fuel_analysis.as_ref().filter(|f| f.fuel_start != 0.0) else {
            recs.push(rec("green", l.get("setup.fuel.no_data"), l.get("setup.fuel.no_data_detail"), None));
            return SetupCategory::new(l.get("setup.category.fuel"), recs, Vec::new());
        };

        let current = vec![
            ("fuel_start".to_string(), SetupValue::Float(fuel.fuel_start)),
            ("fuel_end".to_string(), SetupValue::Float(fuel.fuel_end)),
            ("fuel_per_lap".to_string(), SetupValue::Float(fuel.fuel_per_lap)),
        ];

        if fuel.fuel_end < 0.02 * fuel.fuel_start && fuel.fuel_end > 0.0 {
            recs.push(rec(
                "red",
                l.get("setup.fuel.almost_empty"),
                l.format("setup.fuel.almost_empty_detail", args![fixed(fuel.fuel_end, 1)]),
                None,
            ));
        }

        if fuel.fuel_per_lap > 0.05 * fuel.fuel_start && contains_ignore_case(&a.session_type, "Race") {
            recs.push(rec(
                "yellow",
                l.format("setup.fuel.high_consumption", args![fixed(fuel.fuel_per_lap, 2)]),
                l.get("setup.fuel.high_consumption_detail"),
                None,
            ));
        }

        if recs.is_empty() {
            recs.push(rec(
                "green",
                l.get("setup.fuel.strategy_ok"),
                l.format("setup.fuel.strategy_ok_detail", args![fixed(fuel.fuel_per_lap, 2)]),
                None,
            ));
        }

        SetupCategory::new(l.get("setup.category.fuel"), recs, current)
    }

    // ── Community Setup Comparison ──────────────────────────────────────────

    fn diagnose_community_setup(&self, a: &SessionAnalysis, bench: Option<&CommunitySetupBenchmark>) -> Option<SetupCategory> {
        let l = self.texts;
        let bench = bench?;

        let mut recs = Vec::new();

        // Wing comparison
        if let Some(avg_wing_rear) = bench.avg_wing_rear.filter(|_| a.setup_wing_rear > 0.0) {
            let delta = a.setup_wing_rear - avg_wing_rear;
            if delta.abs() > 3.0 {
                let dir = l.get(if delta > 0.0 { "setup.community.higher" } else { "setup.community.lower" });
                recs.push(rec(
                    "yellow",
                    l.format("setup.community.rear_wing_diff", args![fixed(delta.abs(), 0), dir]),
                    l.format("setup.community.rear_wing_diff_detail", args![float_text(a.setup_wing_rear), fixed(avg_wing_rear, 0)]),
                    Some(vec![adj(
                        "wing_rear",
                        if delta > 0.0 { "down" } else { "up" },
                        l.format("setup.community.rear_wing_target", args![fixed(avg_wing_rear, 0)]),
                    )]),
                ));
            }
        }

        // Brake bias comparison
        if let Some(avg_brake_bias) = bench.avg_brake_bias.filter(|_| a.setup_brake_bias > 0.0) {
            let delta = a.setup_brake_bias - avg_brake_bias;
            if delta.abs() > 3.0 {
                recs.push(rec(
                    "green",
                    l.format("setup.community.brake_bias_diff", args![signed_one_decimal(delta)]),
                    l.format("setup.community.brake_bias_diff_detail", args![fixed(a.setup_brake_bias, 1), fixed(avg_brake_bias, 1)]),
                    None,
                ));
            }
        }

        // TC comparison
        if let Some(avg_tc) = bench.avg_traction_control.filter(|_| a.setup_traction_control > 0) {
            let delta = a.setup_traction_control as f32 - avg_tc;
            if delta.abs() >= 2.0 {
                recs.push(rec(
                    "green",
                    l.format("setup.community.tc_diff", args![a.setup_traction_control.to_string(), fixed(avg_tc, 0)]),
                    l.get("setup.community.tc_diff_detail"),
                    None,
                ));
            }
        }

        if recs.is_empty() {
            return None;
        }

        Some(SetupCategory::new(l.get("setup.category.community"), recs, Vec::new()))
    }

    // ── Narrative Builder ───────────────────────────────────────────────────

    fn build_narrative(&self, all_recs: &[SetupRecommendation], a: &SessionAnalysis) -> String {
        let l = self.texts;
        let mut sb = Lines::new();
        sb.line(l.format("setup.narrative.analysis_for", args![&a.car, &a.track]));

        if a.rain_density > 0.1 {
            sb.line(l.get("setup.narrative.wet_warning"));
        }

        let category = |r: &SetupRecommendation| r.category.clone().unwrap_or_default();

        // Red recommendations first
        let reds: Vec<&SetupRecommendation> = all_recs.iter().filter(|r| r.severity == "red").collect();
        if !reds.is_empty() {
            sb.blank();
            sb.line(l.get("setup.narrative.priority"));
            for r in &reds {
                sb.line(format!("  🔴 [{}] {}", category(r), r.text));
            }
        }

        // Yellow recommendations
        let yellows: Vec<&SetupRecommendation> = all_recs.iter().filter(|r| r.severity == "yellow").collect();
        if !yellows.is_empty() {
            sb.blank();
            sb.line(l.get("setup.narrative.attention_points"));
            for y in &yellows {
                sb.line(format!("  🟡 [{}] {}", category(y), y.text));
            }
        }

        if reds.is_empty() && yellows.is_empty() {
            sb.blank();
            sb.line(l.get("setup.narrative.well_balanced"));
        } else if let Some(top) = all_recs.first() {
            sb.blank();
            sb.line(l.format("setup.narrative.top_recommendation", args![&top.text, &top.detail]));
        }

        sb.into_string()
    }
}

fn severity_order(severity: &str) -> i32 {
    match severity {
        "red" => 0,
        "yellow" => 1,
        _ => 2,
    }
}

// ── Setup Advisor Data Models ───────────────────────────────────────────────

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SetupAdviceResult {
    pub categories: Vec<SetupCategory>,
    pub priority_recommendations: Vec<SetupRecommendation>,
    pub narrative: String,
    pub track: String,
    pub car: String,
    pub is_wet: bool,
}

#[derive(Debug, Clone, PartialEq)]
pub struct SetupCategory {
    pub category: String,
    pub status: String,
    /// What the car has now, by name, in the order the advisor wrote them down.
    pub current_values: Vec<(String, SetupValue)>,
    pub recommendations: Vec<SetupRecommendation>,
}

impl Default for SetupCategory {
    fn default() -> Self {
        SetupCategory {
            category: String::new(),
            status: "green".to_string(),
            current_values: Vec::new(),
            recommendations: Vec::new(),
        }
    }
}

impl SetupCategory {
    pub fn new(category: String, recs: Vec<SetupRecommendation>, current: Vec<(String, SetupValue)>) -> Self {
        // Status = worst severity in recommendations
        let status = if recs.iter().any(|r| r.severity == "red") {
            "red"
        } else if recs.iter().any(|r| r.severity == "yellow") {
            "yellow"
        } else {
            "green"
        };
        SetupCategory { category, status: status.to_string(), current_values: current, recommendations: recs }
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct SetupRecommendation {
    pub severity: String,
    pub text: String,
    pub detail: String,
    pub category: Option<String>,
    pub adjustments: Option<Vec<SetupAdjustment>>,
}

impl Default for SetupRecommendation {
    fn default() -> Self {
        SetupRecommendation {
            severity: "green".to_string(),
            text: String::new(),
            detail: String::new(),
            category: None,
            adjustments: None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Default)]
pub struct SetupAdjustment {
    pub setting: String,
    pub direction: String,
    pub label: String,
}
